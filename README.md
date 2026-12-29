# dotnet console

[![CI](https://github.com/SumraYasmin/dotnet-console/actions/workflows/ci.yml/badge.svg)](https://github.com/SumraYasmin/dotnet-console/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/dotnet-console.svg)](https://www.nuget.org/packages/dotnet-console)

> **Early version (0.x).** It works on real apps (.NET 7 to 10), but options and output may still
> change between versions. Bug reports with the full output are very welcome.

A Rails-console-style prompt for .NET apps. Run it in your project and you get a C# prompt
with your app already booted: your `DbContext` as `db`, every registered service, and your
appsettings for the environment you picked. You don't configure anything.

```
$ dotnet console
Building SampleApp...
Loading SampleApp (Development)...
dotnet console for SampleApp (Development). Type `help` for help, `exit` to leave.
  db, appDbContext  SampleApp.Data.AppDbContext

SampleApp(dev)> db.Users.Where(u => u.Name.StartsWith("L")).ToList()
=> [User { Id = 2, Email = "linus@example.com", Name = "Linus", Posts = [] }]

SampleApp(dev)> var grace = new User { Email = "grace@example.com", Name = "Grace" };
SampleApp(dev)> db.Users.Add(grace); db.SaveChanges()
=> 1

SampleApp(dev)> Get<IGreeter>().Greet("Ada")
=> "Hi, Ada!"
```

## Install

The package is [`dotnet-console` on NuGet](https://www.nuget.org/packages/dotnet-console), owned by
the `SumraYasmin` account. Every version is published by this repository's
[release workflow](https://github.com/SumraYasmin/dotnet-console/actions/workflows/release.yml).

There are two ways to install it. Both give you the same `dotnet console` command.

### Per project (recommended for teams)

Run this once at the root of your repository, and commit the `.config/dotnet-tools.json` file it
creates. `dotnet console` then works from any folder inside the repository:

```bash
dotnet new tool-manifest
dotnet tool install dotnet-console
```

The manifest pins the version, like any other dependency. Everyone who clones the repository
then runs `dotnet tool restore` once, and they all get exactly the same version. An upgrade
(`dotnet tool update dotnet-console`) is a one-line change that goes through code review.

Nothing is added to your app: the manifest only lists developer tools, so the tool never ends up
in your build output or Docker image.

### Global (quickest way to try it)

```bash
dotnet tool install -g dotnet-console
```

This installs it once on your machine, for every project. It's handy for trying it out or for
your own use, but each developer has to install and update it themselves.

### Don't add it as a package reference

Don't add `dotnet-console` to your project's `.csproj` with `PackageReference`. That would ship
the C# compiler (about 17 MB) into your app, and its libraries could clash with your app's own
versions. The tool is built to stay outside your app: it starts your app in a separate process
and keeps its own libraries isolated from it.

### Previews

New features are published as previews first (such as `0.3.0-preview.1`) and become a stable release
after they have run in real apps for a while. NuGet only installs a preview when you ask for one:

```bash
dotnet tool install -g dotnet-console --prerelease
```

`dotnet tool update -g dotnet-console --prerelease` moves to the newest preview, and
`dotnet tool update -g dotnet-console` without the flag stays on stable releases.

### From source

To try changes that aren't released yet, build the package yourself:

```bash
git clone https://github.com/SumraYasmin/dotnet-console.git
cd dotnet-console
dotnet pack src/DotnetConsole -c Release -o artifacts
dotnet tool install -g dotnet-console --add-source artifacts
```

If you already have it installed, use `dotnet tool update` instead of `install`. Don't commit a
per-project manifest that depends on a local `artifacts` folder: it only exists on your machine.

### Requirements

The .NET 8 SDK or newer, plus whichever SDK your app needs to build (the .NET 10 SDK for a .NET 10
app). Your app must target .NET 7, 8, 9 or 10 and use the Generic Host (`WebApplication.CreateBuilder`, `Host.CreateApplicationBuilder` or
`Host.CreateDefaultBuilder`). See [Known limitations](#known-limitations) for what isn't covered yet.

## Usage

```bash
dotnet console                 # Development
dotnet console production      # or: -e Production; asks before each database write
dotnet console -p src/Api      # pick the project when it can't guess
dotnet console --no-build      # skip the build
dotnet console --sandbox       # roll back every database change on exit
dotnet console --no-history    # don't save typed lines
dotnet console production --no-confirm  # don't ask before writes (be careful)
```

It finds the project the way you would: a `.csproj` in the current folder (or a parent folder).
If there's a solution, it picks the web project. It only asks when there's more than one
candidate.

At the prompt:

| You type | You get |
|---|---|
| `db` | Your DbContext, when the app registers exactly one (each context is also available by name, e.g. `appDbContext`) |
| `Get<T>()` | Any registered service |
| `Services` | The app's `IServiceProvider` |
| `query.ToQueryString()` | The SQL a LINQ query would run |
| an expression with no `;` | Its value, printed |
| `db.Users.CountAsync()` | Tasks are awaited for you |
| a mistyped name, like `db.Usrs` | The compiler's error, then `Did you mean Users?` when a close name exists |
| `Tab` | Complete names: `db.Pro<Tab>`, `x => x.Na<Tab>`, `Get<IEm<Tab>` |
| `Up` / `Down` | Earlier lines, saved per project; type a start first to search (`db.<Up>`) |
| `Ctrl+A` / `Ctrl+E`, `Ctrl+Left` / `Ctrl+Right` | Start / end of line, word by word |
| `Ctrl+U` / `Ctrl+K` / `Ctrl+W` | Delete to start / to end / the previous word |
| `Ctrl+C` | Drop the current line (while a query runs: cancel it) |
| `reload!` | Rebuild the app and start a fresh console |
| `exit` or Ctrl+D | Leave |

How results look:

- Objects show their properties: `User { Id = 1, Name = "Ada", Bio = null }`. Anonymous objects
  and records print the same way, without the name: `{ Id = 1, Done = false }`.
- A related object one level down shows only its type (`Customer {...}`), so printing an entity
  never loads half the database. Anonymous objects and records inside a result are shown in full.
- Lists inside an object show their items when they're short plain values (`Tags = ["a", "b"]`),
  otherwise a count (`Posts = [3 items]`). A query inside an object is never run (`[...]`).
- Text with line breaks, like the SQL from `ToQueryString()`, prints as its lines in a `"""` block.
- A line that writes through EF Core but doesn't print the count adds a note:
  `Wrote 1 row to the database.` If the line failed after saving, the note says the rows are
  saved; rows in a transaction your code opened count once it commits.
- A type with its own `ToString()` (or a record with its own `PrintMembers`) prints that instead.

All your project's namespaces, plus `System.Linq` and `Microsoft.EntityFrameworkCore`, are
imported, so `User` works instead of `MyApp.Models.User`. The SQL EF runs shows up the same
way it does when your app runs, through your app's own logging settings.

## History

Lines you type are saved per project in `~/.dotnet-console/history/`, so Up-arrow brings back
earlier queries, even from yesterday. Anything you type ends up there, including connection
strings, tokens or customer data in a query.

- On Linux and macOS, the folder and files are readable only by you.
- To stop saving, start with `dotnet console --no-history`, or set `DOTNET_CONSOLE_NO_HISTORY=1`
  in your shell profile to turn it off for good. Up-arrow still works within the session.
- To clear it, delete the folder.

## Production

`dotnet console production` boots the app with its production settings, so it reaches the
production database. The console makes that hard to miss and asks before a line writes anything:

```
SampleApp(prod)> var user = db.Users.First(u => u.Email == "ada@example.com"); user.Name = "Ada L"; db.SaveChanges()
Production: save to the database through AppDbContext? 0 added, 1 changed, 0 deleted.
Type yes to go ahead: yes
=> 1
SampleApp(prod)> db.Posts.Where(p => !p.Published).ExecuteDelete()
Production: run this SQL?
  DELETE FROM "Posts" AS "p"
  WHERE NOT ("p"."Published")
Type yes to go ahead: no
Not written: you didn't answer yes.
```

- **Reads never ask.** Queries, `Count()`, `ToList()` and `FromSql` reads run as usual.
- **Writes ask once per line:** `SaveChanges` (with what it will add, change and delete),
  `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSql`, migrations, and other SQL that writes or changes
  the schema. One `yes` covers the rest of that line, so a loop that saves 100 times asks once.
- **Anything but `yes` (or `y`) stops the write.** The line fails at that point and the
  database is unchanged. Changes you made to entities are still tracked in memory;
  `db.ChangeTracker.Clear()` drops them.
- **The questions cover every DbContext in the app**, including ones your services or a new DI
  scope create, because the console listens to EF Core's own events.
- **Background writes are stopped.** A task a line left running that writes after the line has
  finished is declined with a message, since nobody can be asked at the prompt. `await` it instead.
- **If the console can't attach to EF Core's events, it doesn't start** in Production, rather than
  promise questions that never come. `--sandbox` or `--no-confirm` still work.
- **It covers EF Core only.** Code that writes through Dapper, plain ADO.NET, an HTTP API or a
  queue isn't asked about. Neither is a database function that writes when called from a
  `SELECT` through `FromSql`, since the SQL looks like a read.
- **Ctrl+C at the question, then Enter**, cancels the write.
- **The prompt turns red** and the banner says PRODUCTION, so you can tell the window apart.
- `--sandbox` in Production doesn't ask, since everything is rolled back anyway.
  `--no-confirm` turns the questions off.
- **Only the environment named `Production` is guarded.** Others, such as `Staging`, aren't.

## Sandbox

`dotnet console --sandbox` works like `rails console --sandbox`. Every registered DbContext runs
in one database transaction, and that transaction is rolled back when you leave. Contexts the app
makes later, through `IDbContextFactory`, a new DI scope or `new`, join that same transaction,
so services that make their own context are rolled back too. Change anything,
look at the result, walk away:

```
SampleApp(dev, sandbox)> db.Users.Add(new User { Name = "Test" }); db.SaveChanges()
=> 1
SampleApp(dev, sandbox)> db.Posts.ExecuteDelete()
=> 2
SampleApp(dev, sandbox)> exit
Sandbox: rolled back all database changes.
```

- **A line that fails undoes only itself** (through a savepoint), so one SQL error doesn't break
  the rest of the session. If that line had already saved entities, EF's change tracker is cleared
  too, so it doesn't keep rows the database no longer has.
- **If code commits or rolls back the sandbox transaction** (`db.Database.CommitTransaction()`,
  say), the console stops at once and says so. A commit is real and can't be undone.
- **If the console is killed**, the database discards the uncommitted transaction on its own.
- **It only covers the database.** Emails, API calls, files and queue messages your code sends
  really happen.
- **A context that can't join the transaction can't write.** For example, a DbContext type the
  app didn't register, one on another database (a tenant's, a read replica), or one built on a
  connection that was already open. It still reads its own database, but its writes are refused
  with a message, so nothing is saved for real by surprise.
- **Code that writes outside EF Core isn't covered**: Dapper or plain ADO.NET on a connection
  of its own.
- **Code that starts its own transaction fails** with "already in a transaction": EF Core can't
  nest transactions. Run that code without `--sandbox`.
- **Rows you change stay locked until you leave**, so don't keep a sandbox open for long against
  a busy shared database. On SQLite the lock covers the whole file: other processes can write until
  the sandbox first writes (in WAL mode) or first reads or writes (in the default journal mode).
- **Not supported:** apps whose database retries failed commands (`EnableRetryOnFailure`, common
  with Azure SQL), because EF Core rejects every query inside a manual transaction, and the EF Core
  in-memory database. The console says so and doesn't start.

## How it works

1. **Find and build** the project, then ask MSBuild where the output DLL is.
2. **Start a child process inside your app's runtime** (`dotnet exec --depsfile app.deps.json
   --runtimeconfig app.runtimeconfig.json`). This is what `dotnet ef` does, so your app's
   package versions win any conflict.
3. **Boot your `Program.cs` up to `builder.Build()`**, then stop it. .NET's hosting builders
   announce `HostBuilt` on a `DiagnosticListener`. The console grabs the host there and stops
   `Main`, so no web server or background services start. `dotnet ef` and
   `WebApplicationFactory` use the same mechanism.
4. **Open one DI scope for the session** and find registered `DbContext` types in your code.
5. **Compile each line with Roslyn scripting**, keeping variables between lines.
   The tool and its Roslyn load in their own `AssemblyLoadContext`, so they never clash with a
   Roslyn your app already ships (for example through `Microsoft.EntityFrameworkCore.Design`).
   Everything else is shared, so the prompt sees your app's real types and objects.

What runs and what doesn't:

| Runs | Doesn't run |
|---|---|
| `Main` up to the host's `Build()`, e.g. `DotNetEnv.Env.Load()`, Key Vault configuration | Code after `Build()`: migrations, seeding, `app.Map...`, `app.Run()` |
| Service registration: `builder.Services...`, or `Startup.ConfigureServices` | `Startup.Configure` (the middleware pipeline) |
| Constructors of services you ask for with `Get<T>()` | Hosted and background services (`IHostedService`, `BackgroundService`) |

So settings and secrets your app loads before `Build()` are there in the console, and startup
jobs (say, rebuilding a search index on start) are not.

## Developing

```bash
dotnet build
dotnet test
```

`dotnet test` runs unit tests and end-to-end tests. The end-to-end tests boot real apps with the
tool and type lines into it: `samples/SampleApp` (.NET 8, EF Core), `tests/Fixtures/Net7App`
(.NET 7, ships its own Roslyn), `tests/Fixtures/Net9App` (.NET 9), `tests/Fixtures/Net10App`
(.NET 10, ships a newer Roslyn than the tool's) and `tests/Fixtures/WorkerApp` (Generic Host, no
EF Core). They need the .NET 10 SDK, plus the .NET 7, 8 and 9 runtimes.

Run the tool from source against the sample:

```bash
cd samples/SampleApp
dotnet ../../src/DotnetConsole/bin/Debug/net8.0/dotnet-console.dll
```

Try the packed tool locally without installing it globally:

```bash
dotnet pack src/DotnetConsole -c Release -o artifacts
dotnet tool install dotnet-console --tool-path .tools --add-source artifacts
PATH="$PWD/.tools:$PATH" dotnet console -p samples/SampleApp
```

## Known limitations

What is and isn't covered today, so you know what to expect:

- **.NET 9 and .NET 10 apps are tested from 0.3.0.** CI covers apps on .NET 7, 8, 9 and 10.
- **C# 13 at the prompt.** The prompt compiles with the tool's own compiler, so C# 14 syntax isn't
  available yet, even in a .NET 10 app. Your app's own code can use any version.
- **Databases:** CI runs against SQLite only. SQL Server and PostgreSQL go through the same EF Core
  calls, but have no automated tests yet.
- **Windows:** the code runs in CI on Windows, but the interactive keys (Tab, arrows, Ctrl+C)
  have only been tried by hand on macOS.
- **Terminals that can't report the cursor position** (some editor shells and bare
  pseudo-terminals) hang before the first prompt. Run `TERM=dumb dotnet console` there: it reads
  plain lines, without Tab completion or history, and Ctrl+C at the prompt leaves the console.
- **App setups:**
  - `db` is set only when the app registers exactly one DbContext. With several, each one is
    available under its own name.
  - A DbContext in a separate class-library project hasn't been tested yet. `Startup.cs` apps
    and `AddDbContextFactory` have been tried on a real app.
- **Your app's startup runs up to the host's `Build()`.** Code before that line runs, for example
  loading `.env` or reading configuration from Azure Key Vault. Code after it (migrations,
  seeding, `app.Run()`), `Startup.Configure` and hosted services don't. See
  [How it works](#how-it-works).
- **Sandbox mode** and **Production questions** have their own limits; see [Sandbox](#sandbox)
  and [Production](#production).

Found something that isn't listed? Please
[open an issue](https://github.com/SumraYasmin/dotnet-console/issues) with the full output.

## Roadmap

- Tables for lists of entities
- More app setups, starting with DbContexts in other projects
- A startup script per project (like `.irbrc`)
- Syntax highlighting at the prompt

## License

MIT
