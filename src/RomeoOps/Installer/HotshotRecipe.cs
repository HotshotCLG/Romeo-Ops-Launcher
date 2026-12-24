using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RomeoOps.Installer;

// Fork: rebuilds a captured setup (mod files, load order, MCM and co-op settings).
// Looks for a "recipe" folder and the mod archives next to the launcher EXE.
public sealed partial class InstallPipeline
{
    private static string HotshotDir => Path.GetDirectoryName(Environment.ProcessPath!)!;
    private static string RecipeDir => Path.Combine(HotshotDir, "recipe");
    private static bool HasRecipe => File.Exists(Path.Combine(RecipeDir, "files.json"));

    // MO2 mod folder -> archive it comes from
    private static readonly (string Mod, string Archive)[] RecipeSources =
    {
        ("ScreenSpaceShaders_Update_", "ScreenSpaceShaders_Update_24_Hotfix2.zip"),
        ("Atmospherics 2.69 hotfix 1 SSS24", "Atmospherics_2.69_hotfix_1_SSS24.7z"),
        ("Glossy Puddles Overhaul", "Glossy Puddles Overhaul v3.2 - Erandis.7z"),
        (Pins.XrModName, Pins.XrFileName),
        (Pins.PatchModName, "xrr_patches.zip")
    };

    private sealed record RecipeFile(string mod, string path, string hash);
    private sealed record RecipeList(RecipeFile[] files);

    // Run before the long install so a missing file fails in seconds, not hours.
    private static void RequireRecipeInputs(PipelineRequest request)
    {
        if (!HasRecipe || !request.InstallCoOp) return;
        var missing = new[] { "modlist.txt", "axr_options.ltx", "coop.ltx" }
            .Where(name => !File.Exists(Path.Combine(RecipeDir, name))).Select(name => @"recipe\" + name)
            .Concat(RecipeSources.Select(s => s.Archive).Where(name => !File.Exists(Path.Combine(HotshotDir, name))))
            .ToList();
        if (missing.Count > 0)
            throw new PipelineException("Put these next to the launcher, then run again: " + string.Join(", ", missing));
    }

    private async Task ApplyRecipeAsync(PipelineRequest request, InstallLayout layout, CancellationToken token)
    {
        if (!HasRecipe) return;
        if (!request.InstallCoOp)
        {
            _log.Warning("Recipe found but co-op is off, so it was not applied.");
            return;
        }
        BeginStep("HOTSHOT SETUP", 97, 100);
        var sevenZip = await EnsureSevenZipAsync(Path.Combine(layout.Tools, "stalker-gamma-cli-" + Pins.CliVersion), token).ConfigureAwait(false);
        var recipe = JsonSerializer.Deserialize<RecipeList>(File.ReadAllText(Path.Combine(RecipeDir, "files.json")))
            ?? throw new PipelineException(@"recipe\files.json is empty.");
        var work = Path.Combine(layout.Staging, "hotshot");
        if (Directory.Exists(work)) Directory.Delete(work, true);

        // Match every recorded file by content BEFORE changing anything.
        var plan = new List<(string From, string To)>();
        for (var i = 0; i < RecipeSources.Length; i++)
        {
            var (mod, archive) = RecipeSources[i];
            var extract = Path.Combine(work, i.ToString());
            await ExtractAsync(sevenZip, Path.Combine(HotshotDir, archive), extract, token).ConfigureAwait(false);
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
            File.Copy(Path.Combine(RecipeDir, "axr_options.ltx"), axr, true);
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
        var wanted = File.ReadAllLines(Path.Combine(RecipeDir, "modlist.txt")).ToList();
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
        if (absent.Count > 0)
            _log.Warning("Now tick these on the Add-ons tab: " + string.Join(", ", absent));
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
        var cvars = File.ReadAllLines(Path.Combine(RecipeDir, "coop.ltx"), latin1)
            .Where(l => l.StartsWith("xrr_", StringComparison.Ordinal) && !l.StartsWith(nameKey, StringComparison.Ordinal))
            .Append(player).ToList();
        var keys = cvars.Select(l => l.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(userLtx)!);
        File.WriteAllLines(userLtx, old.Where(l => !keys.Contains(l.Split(' ')[0])).Concat(cvars), latin1);
    }
}
