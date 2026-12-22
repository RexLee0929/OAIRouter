using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OAIRouter;

public static partial class UsageStats
{
    private const string DefaultFile = "usage.jsonl";
    private static readonly Regex FileName = new(@"\Ausage-[0-9]{8}-[0-9]{6}-[0-9a-f]{12}\.jsonl\z", RegexOptions.CultureInvariant);
    private sealed record Selection(string Active, string? Previous);
    private static Selection _selection = new(DefaultFile, null);
    private static string ArchiveDirectory => Path.Combine(ConfigStore.Dir, "usage-files");
    private static string SelectionPath => Path.Combine(ConfigStore.Dir, "usage-selection.json");

    public static string FilePath { get { lock (Gate) return PathFor(_selection.Active); } }
    public static string ActiveFile { get { lock (Gate) return _selection.Active; } }
    public static string? PreviousFile { get { lock (Gate) return _selection.Previous; } }

    private static bool ValidName(string? name) => name == DefaultFile || (name is { Length: 40 } && FileName.IsMatch(name));
    private static string PathFor(string name) => Path.Combine(name == DefaultFile ? ConfigStore.Dir : ArchiveDirectory, name);

    private static void GuardDataPath(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("统计文件和统计目录不支持链接。");
    }

    private static string CheckedPath(string name)
    {
        if (!ValidName(name)) throw new IOException("请选择本程序管理的统计文件。");
        if (name != DefaultFile) GuardDataPath(ArchiveDirectory);
        var path = PathFor(name);
        GuardDataPath(path);
        return path;
    }

    public static List<string> AvailableFiles()
    {
        lock (Gate)
        {
            var names = new List<string> { DefaultFile };
            GuardDataPath(ArchiveDirectory);
            if (Directory.Exists(ArchiveDirectory))
                names.AddRange(Directory.EnumerateFiles(ArchiveDirectory, "usage-*.jsonl",
                    new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                    .Select(Path.GetFileName).OfType<string>().Where(ValidName).OrderByDescending(n => n, StringComparer.Ordinal));
            return names;
        }
    }

    private static Selection ReadSelection()
    {
        GuardDataPath(SelectionPath);
        if (!File.Exists(SelectionPath)) return new(DefaultFile, null);
        var selection = JsonSerializer.Deserialize<Selection>(File.ReadAllText(SelectionPath));
        if (selection is null || !ValidName(selection.Active)) throw new JsonException("统计文件选择无效。");
        return selection with { Previous = ValidName(selection.Previous) && selection.Previous != selection.Active ? selection.Previous : null };
    }

    public static void CreateUsageFile()
    {
        lock (Gate)
        {
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var name = FormattableString.Invariant($"usage-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}.jsonl");
            var path = CheckedPath(name);
            Directory.CreateDirectory(ArchiveDirectory);
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write)) { }
            try { SwitchLocked(name); }
            catch
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
        Changed?.Invoke();
    }

    public static void SwitchUsageFile(string name)
    {
        lock (Gate)
        {
            if (_selection.Active == name) return;
            SwitchLocked(name);
        }
        Changed?.Invoke();
    }

    public static void SwitchToPreviousUsageFile()
    {
        lock (Gate)
            SwitchLocked(_selection.Previous ?? throw new IOException("没有上一个统计文件。"));
        Changed?.Invoke();
    }

    private static void SwitchLocked(string name)
    {
        var path = CheckedPath(name);
        using (File.Open(path, name == DefaultFile ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite)) { }
        var records = ReadRecords(path);
        var selection = new Selection(name, _selection.Active);
        Directory.CreateDirectory(ConfigStore.Dir);
        GuardDataPath(SelectionPath);
        ReplaceJson(SelectionPath, selection);
        _selection = selection;
        Items.Clear();
        Items.AddRange(records);
    }

    private static void ReplaceJson<T>(string path, T value)
    {
        var temp = path + ".tmp";
        GuardDataPath(temp);
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
