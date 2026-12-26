using System.Globalization;
using System.Text;

namespace RomeoOps.Installer;

// Fork: every backroom now opens the same room. This moves what a player kept in the old separate
// rooms into the shared one, in the files Private Backrooms keeps in Anomaly\appdata.
internal static class BackroomsProfile
{
    private const string Shared = "shared_room";

    // Old room -> how far it moves so its furniture keeps its distance to the back wall. The Cordon room
    // was 5 x 4 m and the others were already 8 m deep. A room that is not listed here is left alone.
    private static readonly (string Key, double Dz)[] OldRooms = { ("test_global", 0), ("jupyter", 0), ("rookie_village", -2) };
    private static readonly string[] NewRooms = { "army_warehouse", "great_swamps" };

    // Furniture stays inside a 10 x 8 m room, measured from its middle.
    private const double MaxX = 4.6, MaxZ = 3.7, Gap = 1.0;

    public static void MigrateAll(InstallLayout layout)
    {
        var appdata = Path.Combine(layout.Anomaly, "appdata");
        if (!Directory.Exists(appdata)) return;
        foreach (var file in Directory.GetFiles(appdata, "private_backrooms_profile_*.txt"))
        {
            if (file.Contains(".removed-", StringComparison.Ordinal)) continue;
            var text = Migrate(File.ReadAllText(file, Encoding.Latin1));
            if (text == null) continue;
            Directory.CreateDirectory(layout.Backups);
            File.Copy(file, Path.Combine(layout.Backups, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Path.GetFileName(file)), true);
            // The mod writes both, and reads the .tmp when the other is damaged.
            File.WriteAllText(file + ".tmp", text, Encoding.Latin1);
            File.WriteAllText(file, text, Encoding.Latin1);
        }
    }

    // Null when there is nothing to move.
    internal static string? Migrate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var at = 0;
        if (Read(text, ref at) is not Table root || root.Get("rooms") is not Table rooms) return null;
        var found = OldRooms.Where(old => rooms.Get(old.Key) is Table).ToList();
        if (found.Count == 0) return null;

        var target = rooms.Get(Shared) as Table ?? new Table();
        var pieces = target.Child("pieces");
        var loose = target.Child("loose");
        var missing = target.Child("missing");
        foreach (var (key, dz) in found)
        {
            var room = (Table)rooms.Get(key)!;
            var added = room.Child("pieces").Items.OfType<Table>().ToList();
            var rest = room.Child("loose").Items.OfType<Table>().ToList();
            var gone = room.Child("missing").Items.OfType<Table>().ToList();
            var entries = gone.Select(item => item.Get("entry")).OfType<Table>().ToList();
            foreach (var entry in added.Concat(rest).Concat(entries))
                entry.Place(Math.Clamp(entry.Number("x"), -MaxX, MaxX), entry.Number("z") + dz);

            var taken = pieces.Items.OfType<Table>().Select(Spot).ToList();
            if (Free(added.Select(Spot).ToList(), taken) is { } step)
            {
                foreach (var entry in added.Concat(rest).Concat(entries)) Move(entry, step);
            }
            else
            {
                // No room for the group as it stands, so find a place for each piece.
                foreach (var piece in added)
                {
                    Move(piece, Free([Spot(piece)], taken) ?? (0.2 * (taken.Count % 10 + 1), 0));
                    taken.Add(Spot(piece));
                }
            }
            pieces.Items.AddRange(added);
            loose.Items.AddRange(rest);
            missing.Items.AddRange(gone);
            rooms.Fields.Remove(key);
        }
        rooms.Fields[Shared] = target;
        // Nothing was ever built in the new places, so there is nothing for the mod to take over there.
        foreach (var name in NewRooms) root.Child("migrated").Fields[name] = "true";

        var output = new StringBuilder();
        Write(root, output);
        return output.ToString();
    }

    private static (double X, double Z) Spot(Table entry) => (entry.Number("x"), entry.Number("z"));
    private static void Move(Table entry, (double X, double Z) by) => entry.Place(entry.Number("x") + by.X, entry.Number("z") + by.Z);

    // The shortest move, in half meters, that keeps every spot clear of what is already there.
    // Sideways first, so furniture along the back wall is not put in front of other furniture.
    private static (double X, double Z)? Free(List<(double X, double Z)> spots, List<(double X, double Z)> taken)
    {
        var steps = from x in Enumerable.Range(-18, 37) from z in Enumerable.Range(-14, 29)
            orderby x * x + 9 * z * z, z, x select (X: x * 0.5, Z: z * 0.5);
        foreach (var step in steps)
        {
            var still = step.X == 0 && step.Z == 0;
            if (spots.All(spot =>
                {
                    double x = spot.X + step.X, z = spot.Z + step.Z;
                    if (taken.Any(other => Math.Pow(other.X - x, 2) + Math.Pow(other.Z - z, 2) < Gap * Gap)) return false;
                    if (still) return true;
                    // Inside the walls, and not in front of the doorway.
                    return Math.Abs(x) <= MaxX && Math.Abs(z) <= MaxZ && !(Math.Abs(x) < 1 && z > 2);
                })) return step;
        }
        return null;
    }

    // Values are kept as the text they were written with, so everything that is not moved stays the same.
    private sealed class Table
    {
        public List<object> Items { get; } = [];
        public Dictionary<string, object> Fields { get; } = new(StringComparer.Ordinal);

        public object? Get(string key) => Fields.GetValueOrDefault(key);

        public Table Child(string key)
        {
            if (Get(key) is Table table) return table;
            table = new Table();
            Fields[key] = table;
            return table;
        }

        public double Number(string key) => Get(key) is string value &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;

        public void Place(double x, double z)
        {
            Fields["x"] = x.ToString("0.####", CultureInfo.InvariantCulture);
            Fields["z"] = z.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }

    private static void Write(object value, StringBuilder output)
    {
        if (value is not Table table) { output.Append((string)value); return; }
        output.Append('{');
        var first = true;
        foreach (var item in table.Items)
        {
            if (!first) output.Append(',');
            first = false;
            Write(item, output);
        }
        foreach (var (key, item) in table.Fields.OrderBy(field => field.Key, StringComparer.Ordinal))
        {
            if (!first) output.Append(',');
            first = false;
            output.Append(key).Append('=');
            Write(item, output);
        }
        output.Append('}');
    }

    private static object Read(string text, ref int at)
    {
        Skip(text, ref at);
        var start = at;
        if (Peek(text, at) == '"')
        {
            for (at++; Peek(text, at) != '"'; at++)
                if (text[at] == '\\') at++;
            return text[start..++at];
        }
        if (Peek(text, at) != '{')
        {
            while (at < text.Length && !char.IsWhiteSpace(text[at]) && !",]}=".Contains(text[at])) at++;
            if (at == start) throw Bad(at);
            return text[start..at];
        }

        var table = new Table();
        at++;
        while (true)
        {
            Skip(text, ref at);
            if (Peek(text, at) == '}') { at++; return table; }
            string? key = null;
            if (Peek(text, at) == '[')
            {
                at++;
                if (Read(text, ref at) is not string name) throw Bad(at);
                Skip(text, ref at);
                if (Peek(text, at) != ']') throw Bad(at);
                at++;
                key = "[" + name + "]";
            }
            else if (char.IsAsciiLetter(text[at]) || text[at] == '_')
            {
                var end = at;
                while (Peek(text, end) is '_' or (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) end++;
                var next = end;
                Skip(text, ref next);
                if (Peek(text, next) == '=') { key = text[at..end]; at = next; }
            }
            if (key != null)
            {
                Skip(text, ref at);
                if (Peek(text, at) != '=') throw Bad(at);
                at++;
            }
            var value = Read(text, ref at);
            if (key == null) table.Items.Add(value); else table.Fields[key] = value;
            Skip(text, ref at);
            if (Peek(text, at) == ',') at++;
            else if (Peek(text, at) != '}') throw Bad(at);
        }
    }

    private static void Skip(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
    }

    private static char Peek(string text, int at) => at < text.Length ? text[at] : throw Bad(at);

    private static InvalidDataException Bad(int at) =>
        new("The backrooms stash file cannot be read (at " + at + "). Nothing was changed.");
}
