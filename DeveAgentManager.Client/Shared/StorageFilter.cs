using System.Globalization;
using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Shared;

/// <summary>An item of the Storage page with what its filters need, worked out once.</summary>
/// <param name="Place">Where it is: a Runner's id, or empty for the Manager.</param>
/// <param name="Type">Its extension, lowercase without the dot; empty for none.</param>
public sealed record StorageRow(StorageItemDto Item, Guid Place, string PlaceName, StorageProjectDto Project, string Type, double Days)
{
    public static StorageRow Create(StorageItemDto item, Guid place, string placeName, StorageProjectDto project, DateTime now) =>
        new(item, place, placeName, project, Path.GetExtension(item.Name).TrimStart('.').ToLowerInvariant(), Math.Max(0, (now - item.CreatedAt).TotalDays));
}

/// <summary>Which items the Storage page shows. An empty choice means all; each filter's own numbers leave that filter out.</summary>
public sealed class StorageFilter
{
    private const long K = 1024, M = K * K;

    /// <summary>Where the sliders stop: many small steps where most files are. The last stop has no limit.</summary>
    public static readonly double[] SizeStops = [0, 10 * K, 50 * K, 100 * K, 250 * K, 500 * K, M, 2 * M, 5 * M, 10 * M, 20 * M, 50 * M, 100 * M, 250 * M, 500 * M, double.PositiveInfinity];
    public static readonly double[] AgeStops = [0, 1, 2, 3, 5, 7, 10, 14, 21, 30, 45, 60, 90, 120, 180, 365, double.PositiveInfinity];

    public enum Part { None, Place, Kind, Project, Type, Size, Age }

    public HashSet<Guid> Places { get; } = [];
    public HashSet<StorageKind> Kinds { get; } = [];
    public HashSet<string> Projects { get; } = [];
    public HashSet<string> Types { get; } = [];
    public (int From, int To) Size { get; set; } = (0, SizeStops.Length - 1);
    public (int From, int To) Age { get; set; } = (0, AgeStops.Length - 1);

    public bool Any => Places.Count + Kinds.Count + Projects.Count + Types.Count > 0 || Size != (0, SizeStops.Length - 1) || Age != (0, AgeStops.Length - 1);

    public void Clear()
    {
        Places.Clear();
        Kinds.Clear();
        Projects.Clear();
        Types.Clear();
        Size = (0, SizeStops.Length - 1);
        Age = (0, AgeStops.Length - 1);
    }

    public bool Matches(StorageRow row, Part without = Part.None) =>
        (without == Part.Place || Places.Count == 0 || Places.Contains(row.Place))
        && (without == Part.Kind || Kinds.Count == 0 || Kinds.Contains(row.Item.Kind))
        && (without == Part.Project || Projects.Count == 0 || Projects.Contains(row.Project.Id))
        && (without == Part.Type || Types.Count == 0 || Types.Contains(row.Type))
        && (without == Part.Size || Within(row.Item.Bytes, SizeStops, Size))
        && (without == Part.Age || Within(row.Days, AgeStops, Age));

    private static bool Within(double value, double[] stops, (int From, int To) range) => value >= stops[range.From] && value < stops[range.To];

    /// <summary>The space used between each two stops, by what the other filters leave.</summary>
    public double[] SizeBuckets(IEnumerable<StorageRow> rows) => Buckets(rows.Where(r => Matches(r, Part.Size)), SizeStops, r => r.Item.Bytes);
    public double[] AgeBuckets(IEnumerable<StorageRow> rows) => Buckets(rows.Where(r => Matches(r, Part.Age)), AgeStops, r => r.Days);

    private static double[] Buckets(IEnumerable<StorageRow> rows, double[] stops, Func<StorageRow, double> value)
    {
        var result = new double[stops.Length - 1];
        foreach (var row in rows)
        {
            var at = value(row);
            var bucket = 0;
            while (bucket < result.Length - 1 && at >= stops[bucket + 1]) bucket++;
            result[bucket] += row.Item.Bytes;
        }
        return result;
    }
}

/// <summary>How the Storage page words sizes, ages and what was chosen.</summary>
public static class StorageText
{
    private static string Number(double value) => value.ToString(value < 10 ? "0.#" : "0", CultureInfo.InvariantCulture);

    /// <summary>"3.6 GiB", "208 MiB": short enough to compare at a glance.</summary>
    public static string Size(double bytes) => bytes switch
    {
        <= 0 => "0 KiB",
        >= 1L << 30 => $"{Number(bytes / (1L << 30))} GiB",
        // Not "1024 KiB".
        >= (1L << 20) - 512 => $"{Number(bytes / (1L << 20))} MiB",
        _ => $"{Math.Max(1, Math.Round(bytes / 1024)).ToString(CultureInfo.InvariantCulture)} KiB",
    };

    public static string Items(int count, string word = "item") => $"{count.ToString("N0", CultureInfo.InvariantCulture)} {word}{(count == 1 ? "" : "s")}";

    public static string Age(double days) => days switch
    {
        < 1 => "Today",
        < 2 => "Yesterday",
        < 60 => $"{(int)days} days",
        < 730 => $"{(int)(days / 30.44)} months",
        _ => $"{(int)(days / 365.25)} years",
    };

    private static string Days(double days) => days == 1 ? "1 day" : $"{days:0} days";

    public static string SizeRange((int From, int To) range)
    {
        var (from, to) = (StorageFilter.SizeStops[range.From], StorageFilter.SizeStops[range.To]);
        return (range.From == 0, double.IsInfinity(to)) switch
        {
            (true, true) => "Any size",
            (false, true) => $"{Size(from)} or larger",
            (true, false) => $"Smaller than {Size(to)}",
            _ => $"{Size(from)} to {Size(to)}",
        };
    }

    public static string AgeRange((int From, int To) range)
    {
        var (from, to) = (StorageFilter.AgeStops[range.From], StorageFilter.AgeStops[range.To]);
        return (range.From == 0, double.IsInfinity(to)) switch
        {
            (true, true) => "Any age",
            (false, true) => $"Older than {Days(from)}",
            (true, false) => $"Newer than {Days(to)}",
            _ => $"{from:0} to {Days(to)} old",
        };
    }

    public static string SizeStop(int stop) => double.IsInfinity(StorageFilter.SizeStops[stop]) ? "Largest" : Size(StorageFilter.SizeStops[stop]);
    public static string AgeStop(int stop) => double.IsInfinity(StorageFilter.AgeStops[stop]) ? "Oldest" : stop == 0 ? "Now" : Days(StorageFilter.AgeStops[stop]);

    public static string Kind(StorageKind kind) => kind switch
    {
        StorageKind.File => "Shared files",
        StorageKind.Image => "Shared images",
        _ => "Your uploads",
    };

    public static string KindIcon(StorageKind kind) => kind switch
    {
        StorageKind.File => MudBlazor.Icons.Material.Rounded.InsertDriveFile,
        StorageKind.Image => MudBlazor.Icons.Material.Rounded.Image,
        _ => MudBlazor.Icons.Material.Rounded.Upload,
    };

    public static string KindColor(StorageKind kind) => kind switch
    {
        StorageKind.File => "st-files",
        StorageKind.Image => "st-images",
        _ => "st-uploads",
    };

    /// <summary>"<b>3.6 GiB</b> on the Manager and …": where the space comes free.</summary>
    public static string Place(StorageRow row) => row.Place == Guid.Empty ? "the Manager" : row.PlaceName;
}
