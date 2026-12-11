using System.Security.Cryptography;
using System.Text;

namespace DotnetConsole.Editing;

/// <summary>
/// Lines typed at the prompt, saved per project so Up-arrow brings back yesterday's queries,
/// like irb's history. Stored as one line per entry in ~/.dotnet-console/history/.
/// </summary>
internal sealed class History
{
    public const int MaxEntries = 1000;

    private readonly List<string> _entries;
    private readonly string? _file;

    private History(List<string> entries, string? file)
    {
        _entries = entries;
        _file = file;
    }

    public IReadOnlyList<string> Entries => _entries;

    public static History InMemory(params string[] entries) => new([.. entries], null);

    /// <summary>Loads history from a file; a missing or unreadable file starts empty.</summary>
    public static History Load(string? file)
    {
        var entries = new List<string>();
        try
        {
            if (file is not null && File.Exists(file))
            {
                entries.AddRange(File.ReadAllLines(file).Where(l => l.Length > 0).TakeLast(MaxEntries));
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return new History(entries, file);
    }

    /// <summary>The history file for the app in <paramref name="projectDir"/>.</summary>
    public static string FileFor(string appName, string projectDir)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(projectDir))))[..8].ToLowerInvariant();
        var safeName = string.Concat(appName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".dotnet-console", "history", $"{safeName}-{hash}.txt");
    }

    public void Add(string line)
    {
        line = line.TrimEnd();
        if (line.Trim().Length == 0) return;
        if (_entries.Count > 0 && _entries[^1] == line) return;

        _entries.Add(line);
        if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        Save(line);
    }

    private void Save(string line)
    {
        if (_file is null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);

            // Append normally; rewrite now and then so the file never grows without bound.
            if (File.Exists(_file) && new FileInfo(_file).Length > 256 * 1024)
            {
                File.WriteAllLines(_file, _entries);
            }
            else
            {
                File.AppendAllText(_file, line + Environment.NewLine);
            }
        }
        catch (IOException)
        {
            // History is a convenience: never let it break the console.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
