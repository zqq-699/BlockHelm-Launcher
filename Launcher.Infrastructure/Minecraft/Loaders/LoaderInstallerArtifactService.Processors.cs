/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
        ForgeInstallerPlan plan,
        IReadOnlyList<int> preparedMappingIndices,
        Func<CancellationToken, Task<string>> resolveJava,
        IForgeInstallerRunner runner,
        CancellationToken cancellationToken)
    {
        var client = plan.Client ?? throw InvalidProcessor("MissingClientPlan");
        var versionId = MappingString(client.Version["id"]);
        if (versionId is null || !string.Equals(versionId, expectedVersionId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(MappingString(client.Version["inheritsFrom"]), minecraftVersion, StringComparison.OrdinalIgnoreCase)
            || string.Equals(versionId, minecraftVersion, StringComparison.OrdinalIgnoreCase)
            || !IsSafeRelativePath(versionId) || versionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw InvalidProcessor("UnexpectedVersionIdentity");

        var steps = client.Steps.Where(step => !preparedMappingIndices.Contains(step.Index)).ToArray();
        if (steps.Length != 0)
        {
            var java = await resolveJava(cancellationToken).ConfigureAwait(false);
            await using var installerStream = File.OpenRead(installerPath);
            using var archive = OpenInstallerArchive(installerStream, installerPath);
            var clientJar = Path.Combine(minecraftDirectory, "versions", minecraftVersion, minecraftVersion + ".jar");
            var inputDirectory = Path.Combine(minecraftDirectory, "processor-inputs");
            Directory.CreateDirectory(inputDirectory);
            var isolatedJar = Path.Combine(inputDirectory, "minecraft.jar");
            await CopyProcessorInputAsync(File.OpenRead(clientJar), isolatedJar, cancellationToken).ConfigureAwait(false);

            var values = new Dictionary<string, string>(StringComparer.Ordinal)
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
                var arguments = new List<string> { "-cp", string.Join(Path.PathSeparator, classpath), mainClass };
                foreach (var argument in step.Arguments)
                    arguments.Add(await ResolveArgumentAsync(argument, step.Index).ConfigureAwait(false));

                foreach (var output in step.Outputs)
                {
                    var path = ResolveLibraryPath(minecraftDirectory, output.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                }
                logger.LogInformation("Loader processor starting. ProcessorIndex={ProcessorIndex} Tool={Tool}", step.Index, step.Tool);
                var result = await runner.RunProcessorAsync(java, arguments, minecraftDirectory, cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach (var output in step.Outputs.Where(item => !libraryPaths.Contains(item.RelativePath)))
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
                if (Path.IsPathRooted(argument) || argument.Split('/', '\\').Contains(".."))
                    throw InvalidProcessor("UnscopedArgumentPath", index);

                foreach (System.Text.RegularExpressions.Match match in PlaceholderRegex.Matches(argument))
                {
                    var key = match.Groups["name"].Value;
                    if (values.ContainsKey(key))
                        continue;
                    if (!client.Data.TryGetValue(key, out var value))
                        throw InvalidProcessor("UnknownArgumentVariable", index);
                    if (value.StartsWith('/'))
                    {
                        var entryName = value[1..];
                        if (!IsSafeRelativePath(entryName) || entryName.Contains('\\') || entryName.Contains(':')
                            || archive.GetEntry(entryName) is not { Length: > 0 } entry)
                            throw InvalidProcessor("InvalidProcessorArchiveInput", index);
                        var destination = MinecraftPathGuard.EnsureSafeFileDestination(
                            Path.Combine(inputDirectory, key + Path.GetExtension(entryName)), inputDirectory, "Loader processor input");
                        await CopyProcessorInputAsync(entry.Open(), destination, cancellationToken).ConfigureAwait(false);
                        values.Add(key, destination);
                    }
                    else
                    {
                        if (Path.IsPathRooted(TrimLiteral(value) ?? string.Empty) || value.Split('/', '\\').Contains(".."))
                            throw InvalidProcessor("UnscopedProcessorDataPath", index);
                        values.Add(key, ConvertLiteral(value));
                    }
                }

                var resolved = ConvertLiteral(ResolveExpression(argument, values));
                if (PlaceholderRegex.IsMatch(resolved))
                    throw InvalidProcessor("UnknownArgumentVariable", index);
                return resolved;
            }

            string ConvertLiteral(string value) => value.StartsWith('[') && value.EndsWith(']')
                ? ResolveProcessorCoordinate(value[1..^1], minecraftDirectory)
                : TrimLiteral(value) ?? string.Empty;
        }

        var versions = Path.Combine(minecraftDirectory, "versions");
        var target = MinecraftPathGuard.EnsureSafeFileDestination(
            Path.Combine(versions, versionId, versionId + ".json"), versions, "Loader version metadata");
        await AtomicJsonFileWriter.WriteAsync(target, client.Version, JsonOptions, cancellationToken).ConfigureAwait(false);
        return versionId;
    }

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
