# Changelog

All notable changes to this project are listed here. Versions follow [Semantic Versioning](https://semver.org/);
while the version is 0.x, a minor version (0.3.0) may change options or output.

## 0.4.0 (in preview)

### Added

- **"Did you mean" hints.** A mistyped name gets a suggestion under the compiler's error:
  `db.Projectz` adds `Did you mean Projects?`. It works for variables, types, members,
  extension methods and object initializers, using the same names Tab completion offers.
- **Lines that save say so.** A line that writes through EF Core without printing the count, such
  as `using (var c = ...) { ...; c.SaveChanges(); }`, adds `Wrote 1 row to the database.` It also
  covers `ExecuteUpdate`, `ExecuteDelete` and `ExecuteSql`. A line that fails after saving says
  that those rows are saved, and rows in a transaction you opened are marked as not committed yet.

## 0.3.0

### Added

- **Production safety.** `dotnet console production` shows a red banner and prompt, and asks
  before each line that writes to the database through EF Core: `SaveChanges` (with counts of what
  it adds, changes and deletes), `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSql` and migrations.
  Anything but `yes` (or `y`) stops the write; so does a background task writing after its line finished.
  `--no-confirm` turns this off; `--sandbox` doesn't need it.
- Apps on .NET 9 and .NET 10 are tested and supported. The tool's .NET 8 build runs inside them,
  so the prompt takes C# 13 (C# 14 syntax isn't available yet).

### Fixed

- **`--sandbox` now covers contexts the app makes itself.** A DbContext from `IDbContextFactory`,
  a new DI scope or `new` used to get its own connection outside the sandbox's transaction, so
  its writes were really saved; touching a row the sandbox had changed could also hang until a
  timeout. Such contexts now join the sandbox's connection and transaction when they use the same
  database. A context that can't join (another type, or another database such as a tenant's)
  still reads its own database, but its writes are refused.
- **`exit` always leaves**, even in the middle of an unfinished statement. Before, every line
  after an unfinished one, `exit` included, was added to it. Inside a multi-line string or
  comment, `exit` is still just text.
- With `TERM=dumb`, the console reads plain lines instead of hanging before the first prompt.
  There is no Tab completion or history there, and Ctrl+C at the prompt leaves.
- In a sandbox, a line that fails says it undid its database changes whenever any context wrote
  on it, not only `db`.
- Lines that fail show how long they took, like lines that work, so a slow timeout is visible.
- The banner lists each DbContext once, with all its names (`db, appDbContext`), in one column.
- `--version` shows a short commit id.
- **Anonymous objects and records print like entities.** Strings are quoted, `bool` is
  `true`/`false`, and `null` is shown as `null` rather than nothing, so it differs from `""`.
  Before, they used the compiler's `ToString()`. A record with its own `PrintMembers` (for example,
  to hide a password) still prints its own text.
- **Lists inside a result show their items** when they're short plain values (`Tags = ["a", "b"]`).
  Before, a list inside an anonymous object printed as `` System.Collections.Generic.List`1[System.String] ``.
  Longer lists, and lists of objects, show a count, as before.
- `dotnet console -p path/to/app` now builds the app with the SDK the app's own `global.json`
  asks for. Before, it used the one for the folder you ran it from, so a .NET 10 app failed to
  build when run from a folder pinned to the .NET 8 SDK.

### Changed

- **Text with line breaks prints as lines.** A string like the SQL from `ToQueryString()` is shown
  in a `"""` raw-string block instead of one line full of `\n`. A script reading the output gets
  `=> """` on the result line, with the text on the lines after it.
- **Piped input is echoed.** With input from a pipe or file, each line is printed after its
  prompt, so the output reads like a session: one line per prompt, ending with a newline. Scripts
  that read the output should look for lines starting with `=> ` for results.
- The README now spells out what runs when the console starts: the app's startup up to the host's
  `Build()` (so `.env` loading and Key Vault configuration run), but not `Startup.Configure`,
  hosted services or code after `Build()`.

## 0.2.2

### Fixed

- Results are printed in one piece. Before, the app's own log output (such as EF Core's SQL log)
  could land between `=>` and the value, which split more than half of the results in a session
  that ran queries.

## 0.2.1

### Changed

- The package title, description and tags make it easier to find on nuget.org when searching for
  "dotnet console", "repl" or "efcore". No code changes.

## 0.2.0 (first NuGet release)

The first version published to NuGet. Earlier 0.1.x versions were only built from source.

### Added

- **`dotnet console`**: builds your project, boots it without starting the web server or background
  services, and opens a C# prompt with your services and configuration.
  - Your DbContext is available as `db` (when the app registers exactly one), and every DbContext
    under its own name.
  - `Get<T>()` resolves any registered service.
  - Environments: `dotnet console production`, or `-e Staging`.
  - `-p` picks the project, `--no-build` skips the build, and `reload!` rebuilds and restarts.
- **Rails-style input.** You can leave off `;`. Results are printed, and Tasks are awaited for you.
- **Line editing:**
  - Tab completion from the C# compiler.
  - Up/Down history saved per project, with prefix search.
  - Cursor and word movement, and Ctrl+C to drop a line.
- **`--sandbox`.** Every database change is rolled back when you leave.
  - A failing line undoes only itself.
  - The console stops at once if code commits the sandbox transaction.
  - It refuses to start, and says why, with retrying execution strategies or the in-memory provider.
- **History privacy.** History files are readable only by you on Linux and macOS. `--no-history`
  or `DOTNET_CONSOLE_NO_HISTORY=1` turns saving off.
- **Supported apps:** .NET 7 and .NET 8 apps using the Generic Host, including apps that ship their
  own version of the C# compiler.
