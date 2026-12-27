using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RomeoOps.Installer;

// Fork: our update to MeeMaster's Multiplayer Settings. It adds RE:DONE's population sliders for each player count.
// It is its own MO2 mod that replaces three of the add-on's scripts, so it sits just above the add-on,
// goes on and off with it, and is never mistaken for it.
public static class PopulationScaling
{
    public const string Mod = "ROMEO - Multiplayer Settings REDone";
    private static readonly string Own = Path.Combine("gamedata", "configs", "text", "eng", "ui_st_mp_settings_redone.xml");
    private static readonly string RedoneScript = Path.Combine("gamedata", "scripts", "redone_alife_performance.script");
    internal static readonly CoopAddon Base = CoopAddon.Catalog.Single(addon => addon.Slug == "multiplayer-settings");

    public static bool IsCopy(string folder) => File.Exists(Path.Combine(folder, Own));

    private static string ModFolder(InstallLayout layout) => Path.Combine(layout.Gamma, "mods", Mod);
    private static bool IsMod(string line) => line.Length > 1 && line[0] is '+' or '-';
    private static bool Holds(InstallLayout layout, string line, Func<string, bool> test) =>
        IsMod(line) && test(Path.Combine(layout.Gamma, "mods", line[1..]));

    // True when Multiplayer Settings is on without this version of the update.
    public static bool Outdated(ExistingStack stack)
    {
        if (!CoopAddon.Enabled(stack, Base)) return false;
        var lines = File.ReadAllLines(stack.Profile, ModlistEditor.EncodingFor(stack.Profile)).ToList();
        var placed = lines.ToList();
        Place(stack.Layout, placed);
        return !Current(stack.Layout) || !lines.SequenceEqual(placed);
    }

    public static void Update(ExistingStack stack)
    {
        var layout = stack.Layout;
        using var gate = SavedRun.Lock(layout);
        CoopAddon.RequireIdle(layout);
        Prepare(layout);
        var encoding = ModlistEditor.EncodingFor(stack.Profile);
        var lines = File.ReadAllLines(stack.Profile, encoding).ToList();
        Place(layout, lines);
        Directory.CreateDirectory(layout.Backups);
        File.Copy(stack.Profile, Path.Combine(layout.Backups, "modlist-population-" + Guid.NewGuid().ToString("N") + ".txt"));
        File.WriteAllLines(stack.Profile, lines, encoding);
    }

    // Puts the files in place. The caller holds the lock and sorts out the load order.
    internal static void Prepare(InstallLayout layout)
    {
        if (!Current(layout)) Extract(layout);
        RestoreRomeoBase(layout);
    }

    // The list is stored highest priority first. The update follows Multiplayer Settings: on above it, or off with it.
    internal static void Place(InstallLayout layout, List<string> lines)
    {
        if (!IsCopy(ModFolder(layout))) return;
        bool on = lines.Any(line => line.StartsWith('+') && Holds(layout, line, folder => CoopAddon.Supplies(folder, Base)));
        int First() => lines.FindIndex(line => Holds(layout, line,
            folder => CoopAddon.Supplies(folder, Base) || File.Exists(Path.Combine(folder, RedoneScript))));
        var copies = Enumerable.Range(0, lines.Count).Where(i => Holds(layout, lines[i], IsCopy)).ToList();
        // Already right, wherever it sits above the mods it changes.
        if (copies.Count == 1 && lines[copies[0]] == (on ? "+" : "-") + Mod && (!on || copies[0] < First())) return;

        foreach (var i in copies.AsEnumerable().Reverse())
            if (lines[i][1..].Equals(Mod, StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(i);
            else lines[i] = "-" + lines[i][1..];
        var at = First();
        if (at < 0) at = lines.TakeWhile(line => line.StartsWith('#')).Count();
        lines.Insert(at, (on ? "+" : "-") + Mod);
    }

    // Earlier builds of this launcher set the 1-player population to half of ROMEO's own value.
    // Only that exact set is replaced, so numbers a player picked are kept.
    private static void RestoreRomeoBase(InstallLayout layout)
    {
        var path = Path.Combine(layout.Gamma, "overwrite", "gamedata", "configs", "axr_options.ltx");
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path, Encoding.Latin1);
        string[] old = ["0.5", "1", "1.5", "2"];
        var pages = new Regex(@"(?m)^(\s*mp_settings/mps_p([1-4])/(?:stalker|mutant)_pop\s*= )([0-9.]+)");
        var found = pages.Matches(text);
        if (found.Count != 8 || found.Any(m => !Same(m.Groups[3].Value, old[m.Groups[2].Value[0] - '1']))) return;
        text = pages.Replace(text, m => m.Groups[1].Value + "1");
        text = Regex.Replace(text, @"(?m)^(\s*alife/general/alife_(?:stalker|mutant)_pop\s*= )[0-9.]+", m => m.Groups[1].Value + "1");
        Directory.CreateDirectory(layout.Backups);
        File.Copy(path, Path.Combine(layout.Backups, "axr_options-population-" + Guid.NewGuid().ToString("N") + ".ltx"));
        File.WriteAllText(path, text, Encoding.Latin1);
    }

    private static bool Same(string a, string b) =>
        double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
        double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 0.001;

    private static ZipArchive Open() => new(typeof(PopulationScaling).Assembly.GetManifestResourceStream("extras.mp-settings-redone.zip")
        ?? throw new InvalidDataException("This launcher build is missing the Multiplayer Settings update."), ZipArchiveMode.Read);

    // Only the game files count. Mod Organizer writes to meta.ini by itself.
    private static bool Current(InstallLayout layout)
    {
        using var zip = Open();
        foreach (var entry in zip.Entries.Where(e => e.Name.Length > 0 && e.FullName.StartsWith("gamedata/", StringComparison.Ordinal)))
        {
            var path = Path.Combine(ModFolder(layout), entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return false;
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            if (!File.ReadAllBytes(path).SequenceEqual(memory.ToArray())) return false;
        }
        return true;
    }

    internal static void Extract(InstallLayout layout)
    {
        var work = Path.Combine(layout.Staging, "population-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var zip = Open()) zip.ExtractToDirectory(work);
            var folder = ModFolder(layout);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            Directory.Move(work, folder);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }
}
