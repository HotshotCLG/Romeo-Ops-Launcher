using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RomeoOps.Installer;

// Fork: rebuilds a captured setup (mod files, load order, MCM and co-op settings).
// The recipe is built into the EXE; the mods are downloaded from the fork's release.
public sealed partial class InstallPipeline
{
    private const string ModsUrl = "https://github.com/HotshotCLG/Romeo-Ops-Launcher/releases/download/mods-1/";

    // MO2 mod folder -> archive it comes from. A null hash means the xrRazom step downloads it.
    private static readonly (string Mod, string Archive, string? Sha256)[] RecipeSources =
    {
        ("ScreenSpaceShaders_Update_", "ScreenSpaceShaders_Update_24_Hotfix2.zip",
            "be5c3547f0c0f3a31eb982961812580deb82379e79adb8d2c053fd4dacf9fa08"),
        ("Atmospherics 2.69 hotfix 1 SSS24", "Atmospherics_2.69_hotfix_1_SSS24.7z",
            "2f205dacc55eba2904fdcc87c7cc079e87784f6b7fc4dc50747c03845ffee294"),
        ("Glossy Puddles Overhaul", "Glossy.Puddles.Overhaul.v3.2.-.Erandis.7z",
            "aa1a65f1b0b062aa894f1788ea43fd204847b86c6d4a68dacb532cbbbb76fdcc"),
        (Pins.XrModName, Pins.XrFileName, null),
        (Pins.PatchModName, "xrr_patches.zip",
            "ac7fa9ce326e0ff58e26d19d6f22e067d5a1bf45acc0468a730329101eff6c56")
    };

    private sealed record RecipeFile(string mod, string path, string hash);
    private sealed record RecipeList(RecipeFile[] files);

    private static byte[] RecipeBytes(string name)
    {
        using var resource = typeof(InstallPipeline).Assembly.GetManifestResourceStream("recipe." + name)
            ?? throw new PipelineException("This launcher build is missing " + name + ".");
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        return memory.ToArray();
    }

    private static List<string> RecipeLines(string name, Encoding encoding)
    {
        using var reader = new StreamReader(new MemoryStream(RecipeBytes(name)), encoding);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    // The MeeMaster add-ons that are switched on in the recipe's load order.
    public static CoopAddon[] RecipeAddons()
    {
        var enabled = RecipeLines("modlist.txt", Encoding.UTF8).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return CoopAddon.Catalog.Where(addon => enabled.Contains("+" + addon.Folder)).ToArray();
    }

    private static string RecipeArchive(InstallLayout layout, string archive) => archive == Pins.XrFileName
        ? Path.Combine(layout.Gamma, "downloads", archive)
        : Path.Combine(layout.Tools, "hotshot-mods", archive);

    // Download before the long install so a broken link fails in minutes, not hours.
    private async Task FetchRecipeModsAsync(PipelineRequest request, InstallLayout layout, CancellationToken token)
    {
        if (!request.InstallCoOp) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        foreach (var (_, archive, sha256) in RecipeSources)
        {
            if (sha256 == null) continue;
            var path = RecipeArchive(layout, archive);
            if (File.Exists(path) && FileHasher.Compute(path, "SHA256").Equals(sha256, StringComparison.OrdinalIgnoreCase))
                continue;
            _log.Info("Downloading " + archive + ".");
            await Downloader.DownloadAsync(http, ModsUrl + archive, path, token, null, snap =>
            {
                var pct = snap.Total is > 0 ? (int)(snap.Got * 100 / snap.Total.Value) : 0;
                ReportChild(pct, snap.Format());
            }).ConfigureAwait(false);
            FileHasher.AssertMatch(path, "SHA256", sha256);
        }
    }

    private async Task ApplyRecipeAsync(PipelineRequest request, InstallLayout layout, CancellationToken token)
    {
        if (!request.InstallCoOp) return;
        BeginStep("HOTSHOT SETUP", 97, 100);
        var sevenZip = await EnsureSevenZipAsync(Path.Combine(layout.Tools, "stalker-gamma-cli-" + Pins.CliVersion), token).ConfigureAwait(false);
        var recipe = JsonSerializer.Deserialize<RecipeList>(string.Concat(RecipeLines("files.json", Encoding.UTF8)))
            ?? throw new PipelineException("The built-in recipe is empty.");
        var work = Path.Combine(layout.Staging, "hotshot");
        if (Directory.Exists(work)) Directory.Delete(work, true);

        // Match every recorded file by content BEFORE changing anything.
        var plan = new List<(string From, string To)>();
        for (var i = 0; i < RecipeSources.Length; i++)
        {
            var (mod, archive, _) = RecipeSources[i];
            var extract = Path.Combine(work, i.ToString());
            var source = RecipeArchive(layout, archive);
            await ExtractAsync(sevenZip, source, extract, token).ConfigureAwait(false);
            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(extract, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(file);
                index[Convert.ToHexString(SHA256.HashData(stream))] = file;
            }
            var modDir = Path.GetFullPath(Path.Combine(layout.Gamma, "mods", mod)) + Path.DirectorySeparatorChar;
            foreach (var item in recipe.files.Where(f => f.mod == mod))
            {
                if (!index.TryGetValue(item.hash, out var from))
                    throw new PipelineException(archive + " differs from the recorded copy (" + item.path + ").");
                var to = Path.GetFullPath(Path.Combine(modDir, item.path));
                if (!to.StartsWith(modDir, StringComparison.OrdinalIgnoreCase))
                    throw new PipelineException("Unsafe path in recipe: " + item.path);
                plan.Add((from, to));
            }
        }
        foreach (var (from, to) in plan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, true);
        }
        _log.Info("Recipe mod files installed: " + plan.Count);

        ApplyRecipeModlist(layout);

        // Verify keeps your own settings when the matching "Preserve" box is ticked.
        var fresh = request.Mode == PipelineMode.Install;
        if (fresh || !request.PreserveMcm)
        {
            var configs = Path.Combine(layout.Gamma, "overwrite", "gamedata", "configs");
            var axr = Path.Combine(configs, "axr_options.ltx");
            Directory.CreateDirectory(configs);
            if (File.Exists(axr)) File.Copy(axr, Path.Combine(layout.Backups, "axr_options-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".ltx"), true);
            File.WriteAllBytes(axr, RecipeBytes("axr_options.ltx"));
        }
        if (fresh || !request.PreserveUser) ApplyRecipeCoop(layout);

        ClearCaches(layout.Anomaly);
        TryDeleteDirectory(work);
        _log.Success("Hotshot setup applied.");
    }

    private void ApplyRecipeModlist(InstallLayout layout)
    {
        var encoding = ModlistEditor.EncodingFor(layout.Modlist);
        var current = File.ReadAllLines(layout.Modlist, encoding);
        var wanted = RecipeLines("modlist.txt", Encoding.UTF8);
        var absent = new List<string>();
        for (var i = 0; i < wanted.Count; i++)
        {
            if (!wanted[i].StartsWith('+')) continue;
            var name = wanted[i][1..];
            if (Directory.Exists(Path.Combine(layout.Gamma, "mods", name))) continue;
            // Add-ons are installed later from the Add-ons tab. Anything else means a version mismatch.
            if (!name.StartsWith("MeeMaster - ", StringComparison.Ordinal))
                throw new PipelineException("A mod in the recipe is not installed: " + name + ". Load order was not changed.");
            wanted[i] = "-" + name;
            absent.Add(name);
        }

        var known = wanted.Where(l => l.Length > 1 && l[0] != '#').Select(l => l[1..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extras = current.Where(l => l.Length > 1 && l[0] != '#' && !known.Contains(l[1..])).ToList();
        var at = Math.Min(wanted.TakeWhile(l => l.StartsWith('#')).Count() + 2, wanted.Count);
        wanted.InsertRange(at, extras);

        Directory.CreateDirectory(Path.Combine(layout.Gamma, "mods", CoopAddon.LauncherSeparator));
        File.Copy(layout.Modlist, Path.Combine(layout.Backups, "ROMEO-modlist-recipe-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"), true);
        File.WriteAllLines(layout.Modlist, wanted, encoding);
        // Keep the player's low-res choice from the Add-ons tab.
        if (current.Contains("+" + TextureShrinker.Mod)) TextureShrinker.Apply(layout, layout.Modlist, true);
        if (absent.Count > 0)
            _log.Info("Co-op add-ons still to be added: " + string.Join(", ", absent));
    }

    private void ApplyRecipeCoop(InstallLayout layout)
    {
        var latin1 = Encoding.Latin1;
        var userLtx = Path.Combine(layout.Anomaly, "appdata", "user.ltx");
        var old = File.Exists(userLtx) ? File.ReadAllLines(userLtx, latin1) : Array.Empty<string>();
        const string nameKey = "xrr_player_name ";
        var player = old.FirstOrDefault(l => l.StartsWith(nameKey, StringComparison.Ordinal));
        if (player == null)
        {
            var typed = _callbacks.AskPlayerName?.Invoke()?.Replace("\r", "").Replace("\n", "").Trim();
            player = nameKey + (string.IsNullOrEmpty(typed) ? "Stalker" : typed);
        }
        var cvars = RecipeLines("coop.ltx", latin1)
            .Where(l => l.StartsWith("xrr_", StringComparison.Ordinal) && !l.StartsWith(nameKey, StringComparison.Ordinal))
            .Append(player).ToList();
        var keys = cvars.Select(l => l.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(userLtx)!);
        File.WriteAllLines(userLtx, old.Where(l => !keys.Contains(l.Split(' ')[0])).Concat(cvars), latin1);
    }
}
