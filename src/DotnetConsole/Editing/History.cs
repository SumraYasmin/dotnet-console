using System.Security.Cryptography;
using System.Text;

namespace DotnetConsole.Editing;

/// <summary>
/// Lines typed at the prompt, saved per project so Up-arrow brings back yesterday's queries,
/// like irb's history. Stored as one line per entry in ~/.dotnet-console/history/.
///
/// Typed lines can hold secrets or customer data, so on Linux and macOS the folder and files are
/// readable only by their owner, and DOTNET_CONSOLE_NO_HISTORY=1 (or --no-history) turns saving off.
/// </summary>
internal sealed class History
{
    public const int MaxEntries = 1000;
    public const string DisableVariable = "DOTNET_CONSOLE_NO_HISTORY";

    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyFolder = OwnerOnlyFile | UnixFileMode.UserExecute;

    private readonly List<string> _entries;
    private readonly string? _file;

    private History(List<string> entries, string? file)
    {
        _entries = entries;
        _file = file;
    }

    public IReadOnlyList<string> Entries => _entries;

    public static History InMemory(params string[] entries) => new([.. entries], null);

    /// <summary>Whether the value of <see cref="DisableVariable"/> turns saving off.</summary>
    public static bool IsDisabled(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>Loads history from a file; a missing or unreadable file starts empty.</summary>
    public static History Load(string? file)
    {
        var entries = new List<string>();
        try
        {
            if (file is not null && File.Exists(file))
            {
                entries.AddRange(File.ReadAllLines(file).Where(l => l.Length > 0).TakeLast(MaxEntries));
                MakePrivate(file); // files written by 0.1.x were readable by other users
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
            var folder = Path.GetDirectoryName(_file)!;
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder); // the user profile is already private on Windows
            }
            else
            {
                Directory.CreateDirectory(folder, OwnerOnlyFolder);
                if (!File.Exists(_file))
                {
                    using (new FileStream(_file, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnlyFile }))
                    {
                    }
                }
            }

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

    private static void MakePrivate(string file)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if ((File.GetUnixFileMode(file) & ~OwnerOnlyFile) != 0) File.SetUnixFileMode(file, OwnerOnlyFile);
            var folder = Path.GetDirectoryName(file)!;
            if ((File.GetUnixFileMode(folder) & ~OwnerOnlyFolder) != 0) File.SetUnixFileMode(folder, OwnerOnlyFolder);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
