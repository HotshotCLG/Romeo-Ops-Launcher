using System.IO.Compression;
using System.Net.Http;

namespace RomeoOps.Installer;

// Fork: updates only xrRazom in a finished install. Verify does the same, but reinstalls GAMMA first.
public static class XrUpdate
{
    // Folders of the release ZIP that make up the MO2 mod on GAMMA, in the order its installer applies them.
    // The grass shaders only fit Atmospherics 2.69 hotfix 1, the release the recipe installs.
    internal static readonly string[] ModParts =
    {
        "gamedata",
        Path.Combine("gamma", "gamedata"),
        Path.Combine("options", "GAMMA Grass Instancing", "gamedata")
    };

    private const string Engine = "AnomalyDX11AVX.exe";

    public static bool Needed(ExistingStack stack) => stack.CoOp &&
        !ModdedAnomaly.KnownOverlay(stack.Layout.Anomaly, Path.Combine(stack.Layout.Anomaly, "bin", Engine), true);

    public static async Task RunAsync(ExistingStack stack, Action<string> report, CancellationToken token)
    {
        var layout = stack.Layout;
        using var gate = SavedRun.Lock(layout);
        CoopAddon.RequireIdle(layout);
        var zip = await FetchAsync(layout, report, token).ConfigureAwait(false);

        var work = Path.Combine(layout.Staging, "xrrazom-" + Guid.NewGuid().ToString("N"));
        try
        {
            report("Unpacking xrRazom...");
            var source = Path.Combine(work, "zip");
            ZipFile.ExtractToDirectory(zip, source);
            var bin = Path.Combine(source, "Anomaly", "bin");
            var companion = Path.Combine(source, "Anomaly", "gamedata");
            foreach (var folder in ModParts.Select(part => Path.Combine(source, part)).Append(companion))
                if (!Directory.Exists(folder)) throw new InvalidDataException("The xrRazom ZIP is missing " + Path.GetRelativePath(source, folder) + ".");
            if (!File.Exists(Path.Combine(bin, Engine))) throw new InvalidDataException("The xrRazom ZIP is missing " + Engine + ".");

            var mod = Path.Combine(work, "mod");
            foreach (var part in ModParts) CopyTree(Path.Combine(source, part), Path.Combine(mod, "gamedata"));

            token.ThrowIfCancellationRequested();
            CoopAddon.RequireIdle(layout);
            report("Installing xrRazom...");
            SwapMod(layout, mod);
            foreach (var old in Pins.LegacyXrFiles.Select(relative => Path.Combine(layout.Anomaly, relative)).Where(File.Exists))
                File.Delete(old);
            CopyTree(companion, Path.Combine(layout.Anomaly, "gamedata"));
            // The engine goes last: until it is replaced, the launcher keeps offering this update.
            CopyTree(bin, Path.Combine(layout.Anomaly, "bin"));

            var shaders = Path.Combine(layout.Anomaly, "appdata", "shaders_cache");
            if (Directory.Exists(shaders)) Directory.Delete(shaders, true);
            ArchiveReference.Record(layout.State, "xrrazom", zip);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }

    private static async Task<string> FetchAsync(InstallLayout layout, Action<string> report, CancellationToken token)
    {
        var zip = Path.Combine(layout.Gamma, "downloads", Pins.XrFileName);
        if (File.Exists(zip))
        {
            report("Checking the xrRazom download...");
            if (FileHasher.Compute(zip, "MD5").Equals(Pins.XrMd5, StringComparison.OrdinalIgnoreCase)) return zip;
        }
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        await Downloader.DownloadAsync(http, Pins.XrDownloadUrl, zip, token, null,
            snap => report("Downloading xrRazom: " + snap.Format())).ConfigureAwait(false);
        FileHasher.AssertMatch(zip, "MD5", Pins.XrMd5);
        return zip;
    }

    private static void SwapMod(InstallLayout layout, string mod)
    {
        string? backup = null;
        if (Directory.Exists(layout.XrModDir))
        {
            Directory.CreateDirectory(layout.Backups);
            backup = Path.Combine(layout.Backups, "xrRazom-Co-op-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.Move(layout.XrModDir, backup);
        }
        try { Directory.Move(mod, layout.XrModDir); }
        catch
        {
            if (backup != null && !Directory.Exists(layout.XrModDir)) Directory.Move(backup, layout.XrModDir);
            throw;
        }
    }

    internal static void CopyTree(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetFileName(path).Equals(Engine, StringComparison.OrdinalIgnoreCase)))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}
