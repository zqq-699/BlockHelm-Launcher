using System.IO.Compression;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure;
using Launcher.Infrastructure.FileSystem;
using Launcher.Infrastructure.Persistence;
using Launcher.Infrastructure.Modpacks;
using Launcher.Infrastructure.CurseForge;

namespace Launcher.Tests.Infrastructure.FileSystem;

public sealed class InstanceContentSafetyTests : TestTempDirectory
{
    [Fact]
    public async Task CanceledModReplacementPreservesExistingContentAndCleansStaging()
    {
        var directory = Path.Combine(TempRoot, "A");
        var mods = Directory.CreateDirectory(Path.Combine(directory, "mods")).FullName;
        var target = Path.Combine(mods, "mod.jar");
        await File.WriteAllTextAsync(target, "keep");
        var source = Path.Combine(TempRoot, "mod.jar");
        await File.WriteAllTextAsync(source, "replacement");
        var instance = new GameInstance { InstanceDirectory = directory };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateServices().Mods.ImportAsync(instance, source, true, cancellation.Token));
        Assert.Equal("keep", await File.ReadAllTextAsync(target));
        Assert.Single(Directory.EnumerateFiles(mods));
    }

    [Theory]
    [InlineData("mods")]
    [InlineData("saves")]
    [InlineData("resourcepacks")]
    [InlineData("shaderpacks")]
    public async Task ImportDoesNotRecreateMissingInstanceDirectory(string kind)
    {
        var directory = Path.Combine(TempRoot, "A");
        Directory.CreateDirectory(directory);
        var instance = new GameInstance { InstanceDirectory = directory };
        var services = CreateServices();
        var archive = Path.Combine(TempRoot, "source.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("world/level.dat").Open());
            writer.Write("world");
        }
        var jar = Path.Combine(TempRoot, "source.jar");
        File.Copy(archive, jar);
        Directory.Move(directory, directory + "-moved");
        try
        {
            switch (kind)
            {
                case "mods": await services.Mods.ImportAsync(instance, jar); break;
                case "saves": await services.Saves.ImportFromArchiveAsync(instance, archive); break;
                case "resourcepacks": await services.Packs.ImportAsync(instance, archive); break;
                default: await services.Shaders.ImportAsync(instance, archive); break;
            }
        }
        catch (IOException) { }
        Assert.False(Directory.Exists(directory));
        Assert.False(Directory.Exists(Path.Combine(directory, kind)));
        Assert.True(Directory.Exists(directory + "-moved"));
    }

    [Fact]
    public async Task SaveImportUsesPreferredDirectoryNameOverArchiveRootFolder()
    {
        var directory = Directory.CreateDirectory(Path.Combine(TempRoot, "instance")).FullName;
        var archive = Path.Combine(TempRoot, "source.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("original-world/level.dat").Open());
            writer.Write("world");
        }

        var result = await CreateServices().Saves.ImportFromArchiveAsync(
            new GameInstance { InstanceDirectory = directory },
            archive,
            "RenamedWorld");

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.ImportedSave);
        Assert.Equal("RenamedWorld", Path.GetFileName(result.ImportedSave!.FullPath));
        Assert.True(File.Exists(Path.Combine(directory, "saves", "RenamedWorld", "level.dat")));
    }

    [Fact]
    public async Task ExportReturnsFileSystemErrorForReparsePointInstanceDirectory()
    {
        var externalTarget = Directory.CreateDirectory(Path.Combine(TempRoot, "external")).FullName;
        var junctionDirectory = Path.Combine(TempRoot, "linked-instance");
        using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/c", "mklink", "/J", junctionDirectory, externalTarget }
        })!)
        {
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        var services = CreateServices();
        var exporter = new ModpackExportService(services.Mods, services.Packs, services.Shaders, new MissingKeyResolver());
        var output = Path.Combine(TempRoot, "pack.mrpack");
        var instance = new GameInstance { InstanceDirectory = junctionDirectory, MinecraftVersion = "1.20.1" };
        var request = new ModpackExportRequest(instance, ModpackExportKind.Modrinth, "Pack", "Author", "1.0", output,
            false, false, false, false, false);

        var result = await exporter.ExportAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Equal(ModpackExportFailureReason.FileSystemError, result.FailureReason);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(TempRoot, "*.tmp"));
    }

    private sealed class MissingKeyResolver : ICurseForgeApiKeyResolver
    {
        public Task<string?> TryResolveAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private (ModService Mods, LocalSaveService Saves, LocalResourcePackService Packs, LocalShaderPackService Shaders) CreateServices()
    {
        var paths = new LauncherPathProvider(Path.Combine(TempRoot, "data"));
        var deletion = new TestDeletion();
        return (new ModService(paths, userFileDeletionService: deletion), new LocalSaveService(paths, userFileDeletionService: deletion),
            new LocalResourcePackService(paths, userFileDeletionService: deletion), new LocalShaderPackService(userFileDeletionService: deletion));
    }

    private sealed class TestDeletion : IUserFileDeletionService
    {
        public void DeleteFile(string path) => File.Delete(path);
        public void DeleteDirectory(string path) => Directory.Delete(path, recursive: true);
    }
}
