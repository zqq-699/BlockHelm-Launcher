/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Launcher.Application.Services;
using Launcher.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

internal sealed record ForgeClientProcessor(
    int Index, string Tool, IReadOnlyList<string> Classpath, IReadOnlyList<string> Arguments,
    IReadOnlyList<ForgeProcessorOutput> Outputs);

internal sealed record ForgeClientInstallPlan(
    JsonObject Version, IReadOnlyDictionary<string, string> Data, IReadOnlyList<ForgeClientProcessor> Steps);

internal sealed partial class LoaderInstallerArtifactService
{
    private static readonly Regex ProcessorArgumentTokens = new(
        "\\\\(?<escaped>.)|'(?<quoted>(?:\\\\.|[^'\\\\])*)'|\\{(?<name>(?:\\\\.|[^}\\\\])+)\\}", RegexOptions.CultureInvariant);
    private static readonly Regex ProcessorArgumentEscape = new("\\\\(.)", RegexOptions.CultureInvariant);

    private static string ReadClientVersionEntry(JsonObject profile)
    {
        var entry = (MappingString(profile["json"]) ?? "/version.json").TrimStart('/');
        if (!IsSafeRelativePath(entry) || entry.Contains('\\') || entry.Contains(':'))
            throw InvalidProcessor("UnsafeVersionEntry");
        return entry;
    }

    private static ForgeClientProcessor ReadClientProcessor(
        JsonObject descriptor, int index, string? tool, IReadOnlyList<ForgeProcessorOutput> outputs)
    {
        if (string.IsNullOrWhiteSpace(tool))
            throw InvalidProcessor("MissingTool", index);
        return new ForgeClientProcessor(index, tool, ReadArray("classpath"), ReadArray("args"), outputs);

        string[] ReadArray(string key)
        {
            if (descriptor[key] is null)
                return [];
            if (descriptor[key] is not JsonArray array || array.Any(item => MappingString(item) is null))
                throw InvalidProcessor("InvalidProcessorArguments", index);
            return array.Select(item => MappingString(item)!).ToArray();
        }
    }

    internal async Task<string> RunClientProcessorsAsync(
        string installerPath,
        string minecraftDirectory,
        string minecraftVersion,
        string expectedVersionId,
        string expectedRuntimeLibrary,
        ForgeInstallerPlan plan,
        IReadOnlyList<int> preparedMappingIndices,
        Func<CancellationToken, Task<string>> resolveJava,
        IForgeInstallerRunner runner,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<IReadOnlySet<int>>>? convertMappings = null)
    {
        var client = plan.Client ?? throw InvalidProcessor("MissingClientPlan");
        var versionId = MappingString(client.Version["id"]);
        if (versionId is null || !VersionDirectoryName.IsSafeDirectoryName(versionId)
            || !string.Equals(MappingString(client.Version["inheritsFrom"]), minecraftVersion, StringComparison.OrdinalIgnoreCase)
            || string.Equals(versionId, minecraftVersion, StringComparison.OrdinalIgnoreCase))
            throw InvalidProcessor("UnexpectedVersionIdentity");

        if (!string.Equals(versionId, expectedVersionId, StringComparison.OrdinalIgnoreCase))
        {
            if (!DeclaresRuntimeLibrary(client.Version, expectedRuntimeLibrary)
                && !plan.AllLibraries.Any(library => MatchesRuntimeLibrary(library.Artifact.LibraryName, expectedRuntimeLibrary)))
                throw InvalidProcessor("UnexpectedVersionIdentity");
            logger.LogDebug("Loader version alias matched its runtime library. VersionId={VersionId} ExpectedVersionId={ExpectedVersionId} Library={Library}",
                versionId, expectedVersionId, expectedRuntimeLibrary);
        }

        string? resolvedJava = null;
        async Task<string> GetJavaAsync() => resolvedJava ??= await resolveJava(cancellationToken).ConfigureAwait(false);
        var failedConversions = convertMappings is null ? new HashSet<int>() : await DownloadDiagnostics.RunStageAsync(logger,
            "MappingsConversion", async () => await convertMappings(await GetJavaAsync().ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false)).ConfigureAwait(false);
        var steps = client.Steps.Where(step => !preparedMappingIndices.Contains(step.Index) || failedConversions.Contains(step.Index)).ToArray();
        var clientJar = Path.Combine(minecraftDirectory, "versions", minecraftVersion, minecraftVersion + ".jar");
        if (steps.Length != 0 && !File.Exists(clientJar))
            throw SafeExceptionLog.Describe(new InvalidDataException("The vanilla client JAR could not be prepared for the loader."),
                "LoaderBaseClientUnavailable", ("MinecraftVersion", minecraftVersion));
        var java = steps.Length != 0
            ? await GetJavaAsync().ConfigureAwait(false)
            : null;

        if (steps.Length != 0)
        {
            await using var installerStream = File.OpenRead(installerPath);
            using var archive = OpenInstallerArchive(installerStream, installerPath);
            var inputDirectory = Path.Combine(minecraftDirectory, "processor-inputs");
            Directory.CreateDirectory(inputDirectory);
            var isolatedJar = Path.Combine(inputDirectory, "minecraft.jar");
            await CopyProcessorInputAsync(File.OpenRead(clientJar), isolatedJar, cancellationToken).ConfigureAwait(false);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SIDE"] = "client",
                ["ROOT"] = minecraftDirectory,
                ["INSTALLER"] = installerPath,
                ["LIBRARY_DIR"] = Path.Combine(minecraftDirectory, "libraries"),
                ["MINECRAFT_JAR"] = isolatedJar,
                ["MINECRAFT_VERSION"] = minecraftVersion
            };
            var libraryPaths = plan.AllLibraries.Select(library => library.Artifact.RelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var output in plan.ProcessorOutputs.Where(output => output.Required && !libraryPaths.Contains(output.RelativePath)))
                Directory.CreateDirectory(Path.GetDirectoryName(ResolveLibraryPath(minecraftDirectory, output.RelativePath))!);
            foreach (var step in steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var scope = logger.BeginScope(new Dictionary<string, object?>
                {
                    ["ProcessorIndex"] = step.Index, ["ProcessorTool"] = step.Tool
                });
                try
                {
                    await DownloadDiagnostics.RunStageAsync(logger, "LoaderProcessor", () => ExecuteStepAsync(step))
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new LoaderProcessorInstallationException(step.Index, exception);
                }
            }

            async Task ExecuteStepAsync(ForgeClientProcessor step)
            {
                var stopwatch = Stopwatch.StartNew();
                var toolPath = ResolveProcessorCoordinate(step.Tool, minecraftDirectory);
                var classpath = new List<string> { toolPath };
                classpath.AddRange(step.Classpath.Select(coordinate => ResolveProcessorCoordinate(coordinate, minecraftDirectory)));
                foreach (var library in classpath)
                {
                    if (!File.Exists(library))
                        throw InvalidProcessor("MissingProcessorLibrary", step.Index);
                }
                using var toolArchive = ZipFile.OpenRead(toolPath);
                var mainClass = ReadProcessorMainClass(await ReadExecutableManifestAsync(toolArchive, cancellationToken)
                    .ConfigureAwait(false), step.Index);
                var processorArguments = new List<string>(step.Arguments.Count);
                foreach (var argument in step.Arguments)
                    processorArguments.Add(await ResolveArgumentAsync(argument, step.Index).ConfigureAwait(false));
                var mappingsOptions = ReadMappingsOptions(processorArguments);
                string? mappingsOutput = null;
                if (mappingsOptions.GetValueOrDefault("task") == "DOWNLOAD_MOJMAPS"
                    && mappingsOptions.GetValueOrDefault("output") is { Length: > 0 } outputPath)
                {
                    mappingsOutput = MinecraftPathGuard.EnsureSafeFileDestination(
                        Path.GetFullPath(outputPath, Path.GetFullPath(minecraftDirectory)), minecraftDirectory, "Loader processor mappings");
                    Directory.CreateDirectory(Path.GetDirectoryName(mappingsOutput)!);
                }
                var arguments = new List<string> { "-cp", string.Join(Path.PathSeparator, classpath), mainClass };
                arguments.AddRange(processorArguments);

                foreach (var output in step.Outputs)
                {
                    var path = ResolveLibraryPath(minecraftDirectory, output.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                }
                logger.LogInformation("Loader processor starting. ProcessorIndex={ProcessorIndex} Tool={Tool}", step.Index, step.Tool);
                var result = await runner.RunProcessorAsync(java!, arguments, minecraftDirectory, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (mappingsOutput is not null && (!File.Exists(mappingsOutput) || new FileInfo(mappingsOutput).Length == 0))
                        throw InvalidProcessor("MissingMappingsOutput", step.Index);
                    foreach (var output in step.Outputs.Where(item => item.Required && !libraryPaths.Contains(item.RelativePath)))
                        await ProcessorOutputInspector.InspectAsync(ResolveLibraryPath(minecraftDirectory, output.RelativePath),
                            output, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    result?.LogAfterFailure(logger);
                    throw;
                }
                logger.LogInformation("Loader processor completed. ProcessorIndex={ProcessorIndex} Tool={Tool} DurationMs={DurationMs} OutputCount={OutputCount}",
                    step.Index, step.Tool, stopwatch.ElapsedMilliseconds, step.Outputs.Count);
            }

            async Task<string> ResolveArgumentAsync(string argument, int index)
            {
                var equals = argument.StartsWith("--", StringComparison.Ordinal) ? argument.IndexOf('=') : -1;
                if (equals >= 0)
                    return argument[..(equals + 1)] + await ResolveArgumentAsync(argument[(equals + 1)..], index).ConfigureAwait(false);
                var literal = TrimLiteral(argument) ?? string.Empty;
                if (Path.IsPathFullyQualified(literal) || HasWindowsDrivePrefix(literal)
                    || literal.Split('/', '\\').Contains(".."))
                    throw InvalidProcessor("UnscopedArgumentPath", index);

                foreach (Match match in ProcessorArgumentTokens.Matches(argument))
                {
                    if (!match.Groups["name"].Success)
                        continue;
                    var key = UnescapeProcessorText(match.Groups["name"].Value);
                    if (values.ContainsKey(key))
                        continue;
                    if (!client.Data.TryGetValue(key, out var value))
                        throw InvalidProcessor("UnknownArgumentVariable", index);
                    if (value.StartsWith('[') && value.EndsWith(']'))
                    {
                        if (PlaceholderRegex.IsMatch(value))
                            throw InvalidProcessor("UnknownArgumentVariable", index);
                        values.Add(key, ResolveProcessorCoordinate(value[1..^1], minecraftDirectory));
                    }
                    else if (value.Length > 1 && value.StartsWith('\'') && value.EndsWith('\''))
                    {
                        var dataLiteral = value[1..^1];
                        if (Path.IsPathFullyQualified(dataLiteral) || HasWindowsDrivePrefix(dataLiteral)
                            || dataLiteral.Split('/', '\\').Contains(".."))
                            throw InvalidProcessor("UnscopedProcessorDataPath", index);
                        values.Add(key, dataLiteral);
                    }
                    else
                    {
                        var entryName = value.StartsWith('/') ? value[1..] : value;
                        if (!IsSafeRelativePath(entryName) || entryName.Contains('\\') || entryName.Contains(':')
                            || archive.GetEntry(entryName) is not { Length: > 0 } entry)
                            throw InvalidProcessor(PlaceholderRegex.IsMatch(value) ? "UnknownArgumentVariable" : "InvalidProcessorArchiveInput", index);
                        var destination = MinecraftPathGuard.EnsureSafeFileDestination(
                            Path.Combine(inputDirectory, "input-" + values.Count + Path.GetExtension(entryName)), inputDirectory, "Loader processor input");
                        await CopyProcessorInputAsync(entry.Open(), destination, cancellationToken).ConfigureAwait(false);
                        values.Add(key, destination);
                    }
                }

                // Resolved values contain literal filesystem paths, which may themselves contain braces.
                var resolved = ProcessorArgumentTokens.Replace(argument, match =>
                    match.Groups["escaped"].Success ? match.Groups["escaped"].Value
                    : match.Groups["quoted"].Success ? UnescapeProcessorText(match.Groups["quoted"].Value)
                    : values[UnescapeProcessorText(match.Groups["name"].Value)]);
                return argument.StartsWith('[') && argument.EndsWith(']')
                    ? ResolveProcessorCoordinate(resolved[1..^1], minecraftDirectory)
                    : resolved;
            }
        }

        var versions = Path.Combine(minecraftDirectory, "versions");
        var target = MinecraftPathGuard.EnsureSafeFileDestination(
            Path.Combine(versions, versionId, versionId + ".json"), versions, "Loader version metadata");
        await AtomicJsonFileWriter.WriteAsync(target, client.Version, JsonOptions, cancellationToken).ConfigureAwait(false);
        return versionId;
    }

    private static string UnescapeProcessorText(string value) => ProcessorArgumentEscape.Replace(value, "$1");

    private static bool HasWindowsDrivePrefix(string value) => value.Length >= 2
        && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool DeclaresRuntimeLibrary(JsonObject version, string coordinate) =>
        version["libraries"] is JsonArray libraries && libraries.OfType<JsonObject>().Any(library =>
            MatchesRuntimeLibrary(MappingString(library["name"]), coordinate));

    private static bool MatchesRuntimeLibrary(string? name, string coordinate) => name is not null
        && (name.Equals(coordinate, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(coordinate + ":", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(coordinate + "@", StringComparison.OrdinalIgnoreCase));

    private static string ResolveProcessorCoordinate(string coordinate, string minecraftDirectory)
    {
        if (!ManagedLibraryArtifactResolver.TryBuildMavenPath(coordinate, null, out var relativePath))
            throw InvalidProcessor("InvalidProcessorCoordinate");
        return ResolveLibraryPath(minecraftDirectory, relativePath);
    }

    private static string ReadProcessorMainClass(string? manifest, int index)
    {
        // JAR manifests fold long attributes with a leading space on continuation lines.
        var main = manifest?.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n ", string.Empty, StringComparison.Ordinal)
            .Split('\n').TakeWhile(line => line.Length > 0)
            .FirstOrDefault(line => line.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase));
        var type = main?["Main-Class:".Length..].Trim();
        if (string.IsNullOrWhiteSpace(type) || type.StartsWith('-') || type.Any(char.IsWhiteSpace))
            throw InvalidProcessor("InvalidProcessorMainClass", index);
        return type;
    }

    private static async Task CopyProcessorInputAsync(Stream source, string path, CancellationToken cancellationToken)
    {
        await using var input = source;
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static InvalidDataException InvalidProcessor(string reason, int? index = null) =>
        SafeExceptionLog.Describe(new InvalidDataException("Loader processor configuration is invalid."),
            "LoaderProcessorInvalid", ("Reason", reason), ("ProcessorIndex", index));
}
