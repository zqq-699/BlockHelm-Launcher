/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Modpacks;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

internal sealed record PreparedLoaderInstaller(string ExecutionInstallerPath, ForgeInstallerPlan Plan);

internal sealed partial class LoaderInstallerArtifactService
{
    public async Task<PreparedLoaderInstaller> PrepareInstallerMappingsAsync(
        string installerPath,
        ForgeInstallerPlan plan,
        string minecraftVersion,
        string minecraftDirectory,
        JsonObject? verifiedVersionMetadata,
        DownloadSourcePreference preference,
        int speedLimit,
        CancellationToken cancellationToken,
        MinecraftDownloadOperationContext? operationContext = null,
        SpeedMeter? speedMeter = null,
        ModpackInstallEnvironment environment = ModpackInstallEnvironment.Client,
        Func<CancellationToken, Task<string>>? resolveJava = null,
        IForgeInstallerRunner? runner = null)
    {
        var mappings = await ReadInstallerMappingsPlanAsync(installerPath, plan, minecraftVersion, minecraftDirectory,
            verifiedVersionMetadata, environment, preference, speedLimit, cancellationToken).ConfigureAwait(false);
        if (mappings is { SanitizedSteps.Count: > 0 } && (resolveJava is null || runner is null))
            return new PreparedLoaderInstaller(installerPath, plan);
        return await PrepareInstallerMappingsAsync(installerPath, plan, mappings, minecraftVersion, minecraftDirectory,
            preference, speedLimit, cancellationToken, operationContext, speedMeter, resolveJava, runner).ConfigureAwait(false);
    }

    private async Task<InstallerMappingsPlan?> ReadInstallerMappingsPlanAsync(
        string installerPath,
        ForgeInstallerPlan plan,
        string minecraftVersion,
        string minecraftDirectory,
        JsonObject? verifiedVersionMetadata,
        ModpackInstallEnvironment environment,
        DownloadSourcePreference preference,
        int speedLimit,
        CancellationToken cancellationToken,
        bool managedClient = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var source = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous);
        using var archive = OpenInstallerArchive(source, installerPath);
        var profile = await ReadObjectAsync(archive, "install_profile.json", required: true, cancellationToken).ConfigureAwait(false);
        if (profile["processors"] is not JsonArray processors)
            return null;

        var side = environment is ModpackInstallEnvironment.Server ? "server" : "client";
        var oppositeSide = environment is ModpackInstallEnvironment.Server ? "client" : "server";
        var values = ReadSideData(profile["data"] as JsonObject, environment);
        values["SIDE"] = side;
        values["MINECRAFT_VERSION"] = minecraftVersion;
        var metadataByVersion = new Dictionary<string, JsonObject?>(StringComparer.Ordinal)
        {
            [minecraftVersion] = verifiedVersionMetadata
        };
        var tasks = new List<(int Index, string RelativePath, ManagedLibraryArtifact? Artifact, bool Sanitize)>();
        for (var index = 0; index < processors.Count; index++)
        {
            if (processors[index] is not JsonObject processor
                || !RunsOnSide(processor, environment))
                continue;
            var options = ReadMappingsOptions((processor["args"] as JsonArray ?? [])
                .Select(arg => ResolveExpression(MappingString(arg), values)).ToArray());
            if (options.GetValueOrDefault("task") != "DOWNLOAD_MOJMAPS")
                continue;
            var mappingSide = options.GetValueOrDefault("side", string.Empty);
            if (!managedClient && mappingSide == oppositeSide)
                continue;
            var mappingVersion = options.GetValueOrDefault("version", string.Empty);
            var sanitize = options.ContainsKey("sanitize");
            string? reason = null;
            if (!IsMappingsTool(processor["jar"]))
                reason = "UnsupportedTool";
            else if (mappingSide is not ("client" or "server") || string.IsNullOrWhiteSpace(mappingVersion)
                || mappingVersion.Contains('{') || mappingVersion.Contains('}')
                || (!managedClient && mappingVersion != minecraftVersion))
                reason = "ProcessorParameters";
            else if (sanitize && (options.GetValueOrDefault("format", "TSRG") != "TSRG"
                || MappingString(processor["jar"])?.StartsWith("net.minecraftforge:installertools:", StringComparison.Ordinal) != true))
                reason = "UnsupportedSanitizeFormat";
            if (!managedClient && reason is not null)
                return UseOriginalInstaller(reason, index);

            var output = options.GetValueOrDefault("output") ?? string.Empty;
            var outputValue = output.Trim('[', ']');
            if (Path.IsPathRooted(outputValue) || outputValue.Split('/', '\\', ':').Any(segment => segment == ".."))
                throw InvalidMappings("UnsafeOutputPath", index, side);
            string? relativePath = null;
            if (output.StartsWith('[') && output.EndsWith(']') && !output.Contains('{') && !output.Contains('}')
                && ManagedLibraryArtifactResolver.TryBuildMavenPath(outputValue, null, out var libraryPath))
            {
                if (!IsSafeRelativePath(libraryPath))
                    throw InvalidMappings("UnsafeOutputPath", index, side);
                _ = ResolveLibraryPath(minecraftDirectory, libraryPath);
                relativePath = libraryPath;
            }

            ManagedLibraryArtifact? artifact = null;
            if (reason is null && relativePath is not null)
            {
                if (!metadataByVersion.TryGetValue(mappingVersion, out var metadata))
                {
                    try
                    {
                        metadata = await VanillaVersionMetadataClient.DownloadVerifiedVersionJsonAsync(httpClient,
                            mappingVersion, preference, speedLimit, downloadSpeedLimitState, logger, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is MinecraftDownloadRequestExecutor.DownloadSourceRequestException
                        or DownloadContentValidationException or JsonException or HttpRequestException)
                    {
                        logger.LogWarning(exception, "Unable to prepare mapping version metadata. MinecraftVersion={MinecraftVersion}", mappingVersion);
                        metadata = null;
                    }
                    metadataByVersion.Add(mappingVersion, metadata);
                }
                artifact = ReadMappingArtifact(metadata, mappingVersion, mappingSide, relativePath);
                if (artifact is null)
                    reason = "VersionMetadata";
            }
            else
                reason ??= "OutputPath";
            if (reason is not null)
            {
                if (!managedClient)
                    return UseOriginalInstaller(reason, index);
                LogProcessorFallback(reason, index);
            }
            if (relativePath is not null)
                tasks.Add((index, relativePath, artifact, sanitize));
        }
        if (tasks.Count == 0)
            return null;

        var prerequisites = plan.PrerequisiteLibraries.ToDictionary(
            library => library.Artifact.RelativePath, StringComparer.OrdinalIgnoreCase);
        var mappingLibraries = new Dictionary<string, ForgeInstallerLibrary>(StringComparer.OrdinalIgnoreCase);
        var indices = new List<int>();
        var processorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitizedSteps = new Dictionary<string, ForgeClientProcessor>(StringComparer.OrdinalIgnoreCase);
        var outputs = plan.ProcessorOutputs.ToDictionary(output => output.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var group in tasks.GroupBy(task => task.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            var artifact = first.Artifact;
            // The download runs before Java. Different writes to one destination must stay in profile order.
            if (artifact is null || group.Any(task => task.Artifact is null
                || first.Sanitize != task.Sanitize || !Compatible(task.Artifact.Sha1, artifact.Sha1)
                || !Compatible(task.Artifact.Size, artifact.Size)))
            {
                foreach (var task in group.Where(task => task.Artifact is not null))
                    LogProcessorFallback("SharedOutput", task.Index);
                processorPaths.Add(group.Key);
                prerequisites.Remove(group.Key);
                continue;
            }
            if (first.Sanitize)
            {
                var descriptor = (JsonObject)processors[first.Index]!;
                sanitizedSteps.Add(group.Key, ReadClientProcessor(descriptor, first.Index, MappingString(descriptor["jar"]), []));
                processorPaths.Add(group.Key);
                prerequisites.Remove(group.Key);
                MergeProcessorOutput(outputs, new ForgeProcessorOutput(group.Key, null));
            }
            else
            {
                AddLibrary(artifact, new Dictionary<string, string>(), prerequisites);
                prerequisites[group.Key] = new ForgeInstallerLibrary(artifact, null);
            }
            mappingLibraries[group.Key] = new ForgeInstallerLibrary(artifact, null);
            indices.AddRange(group.Select(task => task.Index));
        }

        return new InstallerMappingsPlan(side, profile, indices, mappingLibraries, processorPaths, sanitizedSteps, plan with
        {
            PrerequisiteLibraries = prerequisites.Values.OrderBy(library => library.Artifact.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray(),
            RuntimeLibraries = plan.RuntimeLibraries.Where(library => !processorPaths.Contains(library.Artifact.RelativePath)).ToArray(),
            ProcessorOutputs = outputs.Values.OrderBy(output => output.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray()
        });

        void LogProcessorFallback(string reason, int index) => logger.LogWarning(
            "Mappings will run as a loader processor. Reason={Reason} ProcessorIndex={ProcessorIndex} Side={Side}",
            reason, index, side);

        InstallerMappingsPlan? UseOriginalInstaller(string reason, int index)
        {
            logger.LogWarning("Mappings preparation is unsupported; using the original installer. Reason={Reason} ProcessorIndex={ProcessorIndex} Side={Side}",
                reason, index, side);
            return null;
        }
    }

    private static ManagedLibraryArtifact? ReadMappingArtifact(JsonObject? metadata, string version, string side, string relativePath)
    {
        var downloads = metadata?["downloads"] as JsonObject;
        var mappings = downloads?[$"{side}_mappings"] as JsonObject;
        var url = MappingString(mappings?["url"]);
        var sha1 = MappingString(mappings?["sha1"]);
        if (MappingString(metadata?["id"]) != version || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || !MinecraftFileIntegrity.IsSha1(sha1))
            return null;
        long? size = mappings?["size"] is JsonValue sizeValue && sizeValue.TryGetValue<long>(out var bytes) && bytes > 0
            ? bytes : null;
        return new ManagedLibraryArtifact(url!, relativePath, null, "Mojang", sha1, size);
    }

    private async Task<PreparedLoaderInstaller> PrepareInstallerMappingsAsync(
        string installerPath,
        ForgeInstallerPlan originalPlan,
        InstallerMappingsPlan? mappings,
        string minecraftVersion,
        string minecraftDirectory,
        DownloadSourcePreference preference,
        int speedLimit,
        CancellationToken cancellationToken,
        MinecraftDownloadOperationContext? operationContext,
        SpeedMeter? speedMeter,
        Func<CancellationToken, Task<string>>? resolveJava,
        IForgeInstallerRunner? runner)
    {
        if (mappings is null)
            return new PreparedLoaderInstaller(installerPath, originalPlan);

        // Use the same downloader and verified-file handling as installer libraries.
        // Do not remove the Java task until every mapping file has been accepted.
        await MaterializeMappingsAsync(installerPath, mappings, minecraftDirectory, preference, speedLimit, cancellationToken,
            operationContext, speedMeter, parallelDownloads: false).ConfigureAwait(false);
        if (mappings.SanitizedSteps.Count != 0)
        {
            var converterLibraries = mappings.SanitizedSteps.Values.SelectMany(step => step.Classpath.Prepend(step.Tool))
                .Select(coordinate => Path.GetRelativePath(Path.Combine(minecraftDirectory, "libraries"),
                    ResolveProcessorCoordinate(coordinate, minecraftDirectory)).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            await MaterializePrerequisitesAsync(installerPath, mappings.PreparedPlan, minecraftDirectory, preference, speedLimit,
                cancellationToken, operationContext, speedMeter, includeLibrary: converterLibraries.Contains).ConfigureAwait(false);
            var java = await resolveJava!(cancellationToken).ConfigureAwait(false);
            var failed = await ConvertPreparedMappingsAsync(installerPath, mappings, minecraftDirectory, java, runner!, cancellationToken).ConfigureAwait(false);
            if (failed.Count > 0)
            {
                foreach (var path in mappings.SanitizedSteps.Keys)
                    TryDeleteFile(ResolveLibraryPath(minecraftDirectory, path));
                return new PreparedLoaderInstaller(installerPath, originalPlan);
            }
        }
        var profile = mappings.Profile;
        var processors = (JsonArray)profile["processors"]!;
        foreach (var index in mappings.ProcessorIndices.OrderDescending())
            processors.RemoveAt(index);

        var executionPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(installerPath))!,
            $"{Path.GetFileNameWithoutExtension(installerPath)}.bhl-managed-{Guid.NewGuid():N}.jar");
        await using var source = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous);
        using var archive = OpenInstallerArchive(source, installerPath);
        string originalSha256;
        string executionSha256;
        try
        {
            var originalManifest = await ReadExecutableManifestAsync(archive, cancellationToken).ConfigureAwait(false);
            await using (var destination = new FileStream(executionPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous))
            using (var prepared = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsJarSignature(entry.FullName))
                        continue;
                    var copy = prepared.CreateEntry(entry.FullName, CompressionLevel.Fastest);
                    copy.LastWriteTime = entry.LastWriteTime;
                    copy.ExternalAttributes = entry.ExternalAttributes;
                    await using var output = copy.Open();
                    if (entry.FullName == "install_profile.json")
                        await System.Text.Json.JsonSerializer.SerializeAsync(output, profile, JsonOptions, cancellationToken).ConfigureAwait(false);
                    else
                    {
                        await using var input = entry.Open();
                        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Inspect only the edited profile and executable manifest, not every embedded resource.
            if (!await ValidateExecutionCopyAsync(executionPath, profile, originalManifest, cancellationToken).ConfigureAwait(false))
            {
                TryDeleteFile(executionPath);
                logger.LogWarning("Mappings preparation is unsupported; using the original installer. Reason={Reason} Side={Side}",
                    "ExecutionCopyValidation", mappings.Side);
                return new PreparedLoaderInstaller(installerPath, originalPlan);
            }
            source.Position = 0;
            originalSha256 = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            await using var execution = File.OpenRead(executionPath);
            executionSha256 = Convert.ToHexString(await SHA256.HashDataAsync(execution, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            TryDeleteFile(executionPath);
            throw;
        }
        logger.LogInformation(
            "Installer mappings prepared by launcher. Side={Side} MinecraftVersion={MinecraftVersion} MappingFiles={MappingFiles} SkippedProcessors={SkippedProcessors} ProcessorIndices={ProcessorIndices} OriginalInstaller={OriginalInstaller} ExecutionInstaller={ExecutionInstaller} OriginalInstallerSha256={OriginalInstallerSha256} ExecutionInstallerSha256={ExecutionInstallerSha256}",
            mappings.Side, minecraftVersion, mappings.Libraries.Count, mappings.ProcessorIndices.Count, string.Join(",", mappings.ProcessorIndices),
            Path.GetFileName(installerPath), Path.GetFileName(executionPath), originalSha256, executionSha256);
        return new PreparedLoaderInstaller(executionPath, mappings.PreparedPlan);
    }

    private sealed record InstallerMappingsPlan(
        string Side,
        JsonObject Profile,
        IReadOnlyList<int> ProcessorIndices,
        IReadOnlyDictionary<string, ForgeInstallerLibrary> Libraries,
        IReadOnlySet<string> ProcessorPaths,
        IReadOnlyDictionary<string, ForgeClientProcessor> SanitizedSteps,
        ForgeInstallerPlan PreparedPlan);

    private async Task MaterializeMappingsAsync(string installerPath, InstallerMappingsPlan mappings, string minecraftDirectory,
        DownloadSourcePreference preference, int speedLimit, CancellationToken cancellationToken,
        MinecraftDownloadOperationContext? operationContext, SpeedMeter? speedMeter, bool parallelDownloads)
    {
        await MaterializeLibrariesAsync(installerPath,
            mappings.Libraries.Values.Where(library => !mappings.SanitizedSteps.ContainsKey(library.Artifact.RelativePath)), minecraftDirectory,
            preference, speedLimit, cancellationToken, operationContext, speedMeter, parallelDownloads).ConfigureAwait(false);
        if (mappings.SanitizedSteps.Count == 0)
            return;

        await MaterializeLibrariesAsync(installerPath, mappings.SanitizedSteps.Keys.Select(path => mappings.Libraries[path]), RawMappingsDirectory(installerPath),
            preference, speedLimit, cancellationToken, operationContext, speedMeter, parallelDownloads).ConfigureAwait(false);
    }

    private async Task<IReadOnlySet<int>> ConvertPreparedMappingsAsync(string installerPath, InstallerMappingsPlan mappings, string minecraftDirectory,
        string java, IForgeInstallerRunner runner, CancellationToken cancellationToken)
    {
        const string converterClass = "BlockHelmMojangMappings";
        var rawDirectory = RawMappingsDirectory(installerPath);
        try
        {
            var resource = typeof(LoaderInstallerArtifactService).Assembly.GetManifestResourceStream(
                $"Launcher.Infrastructure.Minecraft.{converterClass}.class") ?? throw InvalidProcessor("MissingMappingsConverter");
            await CopyProcessorInputAsync(resource, Path.Combine(rawDirectory, converterClass + ".class"), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && exception is not UnauthorizedAccessException && !SafeExceptionLog.IsDiskFull(exception))
        {
            logger.LogWarning(exception, "Mappings converter is unavailable; using the original processors.");
            return mappings.SanitizedSteps.Values.Select(step => step.Index).ToHashSet();
        }
        var failed = new HashSet<int>();
        foreach (var output in mappings.PreparedPlan.ProcessorOutputs)
        {
            var path = output.RelativePath;
            if (!mappings.SanitizedSteps.TryGetValue(path, out var step))
                continue;
            var destination = ResolveLibraryPath(minecraftDirectory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            InstallerProcessResult? result = null;
            try
            {
                var classpath = step.Classpath.Prepend(step.Tool).Select(coordinate => ResolveProcessorCoordinate(coordinate, minecraftDirectory))
                    .Prepend(rawDirectory);
                result = await runner.RunProcessorAsync(java, ["-cp", string.Join(Path.PathSeparator, classpath), converterClass,
                    ResolveLibraryPath(rawDirectory, path), destination], minecraftDirectory, cancellationToken).ConfigureAwait(false);
                await EnsureValidAsync(destination, output.TrustedSha1, null, "Sanitized loader mappings", cancellationToken,
                    MinecraftFileVerification.Full).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                && exception is not UnauthorizedAccessException && !SafeExceptionLog.IsDiskFull(exception))
            {
                result?.LogAfterFailure(logger);
                TryDeleteFile(destination);
                failed.Add(step.Index);
                logger.LogWarning(exception, "Mappings conversion failed; using the original processor. ProcessorIndex={ProcessorIndex} Artifact={Artifact}", step.Index, path);
                continue;
            }
            logger.LogInformation("Loader mappings converted to TSRG. Artifact={Artifact}", path);
        }
        return failed;
    }

    private static string RawMappingsDirectory(string installerPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(installerPath))!, "raw-mappings");

    private static async Task<bool> ValidateExecutionCopyAsync(
        string path, JsonObject expectedProfile, string? originalManifest, CancellationToken cancellationToken)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var actualProfile = await ReadObjectAsync(archive, "install_profile.json", required: true, cancellationToken).ConfigureAwait(false);
            var manifest = await ReadExecutableManifestAsync(archive, cancellationToken).ConfigureAwait(false);
            return JsonNode.DeepEquals(expectedProfile, actualProfile)
                && manifest is not null && manifest == originalManifest
                && manifest.Split('\n').TakeWhile(line => line.TrimEnd('\r').Length > 0)
                    .Any(line => line.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(line["Main-Class:".Length..]));
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return false;
        }
    }

    private static async Task<string?> ReadExecutableManifestAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry("META-INF/MANIFEST.MF");
        if (entry is null) return null;
        using var reader = new StreamReader(entry.Open());
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsMappingsTool(JsonNode? node)
    {
        var coordinate = MappingString(node)?.Split(':');
        return coordinate is { Length: >= 3 } && coordinate[1] == "installertools"
            && coordinate[0] is "net.minecraftforge" or "net.neoforged.installertools";
    }

    private static Dictionary<string, string> ReadMappingsOptions(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index].Trim();
            if (!argument.StartsWith("--", StringComparison.Ordinal)) continue;
            var equals = argument.IndexOf('=');
            if (equals >= 0)
                options[argument[2..equals]] = TrimLiteral(argument[(equals + 1)..]) ?? string.Empty;
            else if (index + 1 < args.Count
                && !args[index + 1].TrimStart().StartsWith("--", StringComparison.Ordinal))
                options[argument[2..]] = TrimLiteral(args[++index]) ?? string.Empty;
            else
                options[argument[2..]] = string.Empty;
        }
        return options;
    }

    private static bool IsJarSignature(string name)
    {
        if (!name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) return false;
        var file = name["META-INF/".Length..];
        return !file.Contains('/') && (file.StartsWith("SIG-", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(file).ToUpperInvariant() is ".SF" or ".RSA" or ".DSA" or ".EC");
    }

    private static string? MappingString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static InvalidDataException InvalidMappings(string reason, int processor, string side) =>
        SafeExceptionLog.Describe(new InvalidDataException("Installer client mappings cannot be prepared."),
            "InstallerMappingsInvalid", ("Reason", reason), ("ProcessorIndex", processor), ("Side", side));
}
