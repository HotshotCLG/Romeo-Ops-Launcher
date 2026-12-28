using System.IO.Compression;
using System.Security.Cryptography;

namespace RomeoOps.Installer;

// Fork: our co-op fix for MeeMaster's Persistent Stalkers, so joining players stop getting old characters back.
// It is its own MO2 mod that replaces some of the add-on's scripts and adds character saves, so it sits just above the add-on,
// goes on and off with it, and is never mistaken for it.
public static class StalkerSync
{
    public const string Mod = "ROMEO - Persistent Stalkers Sync";
    private static readonly string Own = Path.Combine("gamedata", "configs", "persistent_stalkers_sync.ltx");
    internal static readonly CoopAddon Base = CoopAddon.Catalog.Single(addon => addon.Slug == "persistent-stalkers");

    // SHA-256 of the add-on's scripts we changed, without carriage returns. On any other release the fix
    // stays off, because old scripts under a new release could break it.
    private static readonly (string File, string Hash)[] Known =
    [
        ("persistent_stalkers.script", "F3BB24846352288998A92046F85AF7AE6177EAEC5601539774AE3AE88094E3BA"),
        ("persistent_stalkers_profile.script", "820A5BC90F18EB06E2CB00E31CC931A2B6FE3D9555128346BDA72A29C0D6262E"),
        ("persistent_stalkers_mcm.script", "31C5601A21AE6D72EA27FB3C93B5D150EB1C19CADD13F53C0C8CF9EF2131590F"),
        ("persistent_stalkers_menu.script", "366768306B046890133194BA8B5094230928526AF1031FA40CF286129C143B8D")
    ];

    public static bool IsCopy(string folder) => File.Exists(Path.Combine(folder, Own));

    private static string ModFolder(InstallLayout layout) => Path.Combine(layout.Gamma, "mods", Mod);
    private static bool Holds(InstallLayout layout, string line, Func<string, bool> test) =>
        line.Length > 1 && line[0] is '+' or '-' && test(Path.Combine(layout.Gamma, "mods", line[1..]));

    internal static bool Fits(string folder) => Known.All(known =>
    {
        var path = Path.Combine(folder, "gamedata", "scripts", known.File);
        return File.Exists(path) && Convert.ToHexString(SHA256.HashData(
            File.ReadAllBytes(path).Where(b => b != (byte)'\r').ToArray())) == known.Hash;
    });

    // True when Persistent Stalkers is on, it is the release we changed, and this version of the fix is missing.
    public static bool Outdated(ExistingStack stack)
    {
        var lines = File.ReadAllLines(stack.Profile, ModlistEditor.EncodingFor(stack.Profile)).ToList();
        if (!Wanted(stack.Layout, lines)) return false;
        var placed = lines.ToList();
        Place(stack.Layout, placed);
        return !Current(stack.Layout) || !lines.SequenceEqual(placed);
    }

    // True when Persistent Stalkers is on in a release the fix was not written for.
    public static bool Unsupported(ExistingStack stack) => CoopAddon.Enabled(stack, Base) &&
        !Wanted(stack.Layout, File.ReadAllLines(stack.Profile, ModlistEditor.EncodingFor(stack.Profile)));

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
        File.Copy(stack.Profile, Path.Combine(layout.Backups, "modlist-stalkers-" + Guid.NewGuid().ToString("N") + ".txt"));
        File.WriteAllLines(stack.Profile, lines, encoding);
    }

    // Puts the files in place. The caller holds the lock and sorts out the load order.
    internal static void Prepare(InstallLayout layout)
    {
        if (!Current(layout)) Extract(layout);
    }

    private static bool Wanted(InstallLayout layout, IEnumerable<string> lines)
    {
        // The highest copy that is on is the one the game uses.
        var active = lines.FirstOrDefault(line => line.StartsWith('+') && Holds(layout, line, folder => CoopAddon.Supplies(folder, Base)));
        return active != null && Fits(Path.Combine(layout.Gamma, "mods", active[1..]));
    }

    // The list is stored highest priority first. The fix follows Persistent Stalkers: on above it, or off with it.
    internal static void Place(InstallLayout layout, List<string> lines)
    {
        if (!IsCopy(ModFolder(layout))) return;
        bool on = Wanted(layout, lines);
        int First() => lines.FindIndex(line => Holds(layout, line, folder => CoopAddon.Supplies(folder, Base)));
        var copies = Enumerable.Range(0, lines.Count).Where(i => Holds(layout, lines[i], IsCopy)).ToList();
        // Already right, wherever it sits above the add-on.
        if (copies.Count == 1 && lines[copies[0]] == (on ? "+" : "-") + Mod && (!on || copies[0] < First())) return;

        foreach (var i in copies.AsEnumerable().Reverse())
            if (lines[i][1..].Equals(Mod, StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(i);
            else lines[i] = "-" + lines[i][1..];
        var at = First();
        if (at < 0) at = lines.TakeWhile(line => line.StartsWith('#')).Count();
        lines.Insert(at, (on ? "+" : "-") + Mod);
    }

    private static ZipArchive Open() => new(typeof(StalkerSync).Assembly.GetManifestResourceStream("extras.persistent-stalkers-sync.zip")
        ?? throw new InvalidDataException("This launcher build is missing the Persistent Stalkers fix."), ZipArchiveMode.Read);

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

    private static void Extract(InstallLayout layout)
    {
        var work = Path.Combine(layout.Staging, "stalkers-" + Guid.NewGuid().ToString("N"));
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
