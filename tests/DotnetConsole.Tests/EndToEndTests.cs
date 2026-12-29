namespace DotnetConsole.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EndToEnd
{
    // The fixture apps get built by the tool itself, so these tests must not run at the same time.
    public const string Name = "end-to-end";
}

/// <summary>The real tool against real apps: build, boot, type lines, read the answers.</summary>
[Collection(EndToEnd.Name)]
public class EndToEndTests
{
    private static readonly string Net8App = ConsoleRunner.Fixture("samples/SampleApp");
    private static readonly string Net7App = ConsoleRunner.Fixture("tests/Fixtures/Net7App");
    private static readonly string Net9App = ConsoleRunner.Fixture("tests/Fixtures/Net9App");
    private static readonly string Net10App = ConsoleRunner.Fixture("tests/Fixtures/Net10App");
    private static readonly string WorkerApp = ConsoleRunner.Fixture("tests/Fixtures/WorkerApp");
    private static readonly string SandboxApp = ConsoleRunner.Fixture("tests/Fixtures/SandboxApp");

    [Fact]
    public void Net8_web_app_queries_services_and_errors()
    {
        var result = ConsoleRunner.Run(Net8App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Count()",
            "var ada = db.Users.First(x => x.Name == \"Ada\")",
            "Get<IGreeter>().Greet(\"Test\")",
            "db.Users.CountAsync()",
            "foo",
            "db.Users.First(x => x.Id == 999)",
            "ada.Email",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("db, appDbContext  SampleApp.Data.AppDbContext", result.Output);
        Assert.Contains("=> 2", result.Output);                                   // Count() and CountAsync()
        Assert.Contains("User { Id = 1, Email = \"ada@example.com\", Name = \"Ada\"", result.Output); // var without ;
        Assert.Contains("=> \"Hi, Test!\"", result.Output);                       // app service + config
        Assert.Contains("CS0103: The name 'foo' does not exist", result.Output);  // compile error
        Assert.Contains("InvalidOperationException: Sequence contains no elements", result.Output);
        Assert.Contains("=> \"ada@example.com\"", result.Output);                 // variables survive errors
    }

    [Fact]
    public void Lines_that_write_say_so_and_typos_get_a_hint()
    {
        var result = ConsoleRunner.Run(Net8App,
        [
            "db.Database.EnsureCreated();",
            "{ using var t = db.Database.BeginTransaction(); db.Users.Where(u => u.Id == 1).ExecuteUpdate(s => s.SetProperty(u => u.Name, u => u.Name)); t.Commit(); }",
            "{ using var t = db.Database.BeginTransaction(); db.Users.Where(u => u.Id <= 2).ExecuteUpdate(s => s.SetProperty(u => u.Name, u => u.Name)); }",
            "db.Users.Where(u => u.Id == 1).ExecuteUpdate(s => s.SetProperty(u => u.Name, u => u.Name)); throw new Exception(\"boom\");",
            "db.Usrs.Count()",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("Wrote 1 row to the database.", result.Output);
        Assert.DoesNotContain("Wrote 2 rows", result.Output); // rolled back
        Assert.Contains("Wrote 1 row before the line failed. That is saved.", result.Output);
        Assert.Contains("Did you mean Users?", result.Output);
    }

    [Fact]
    public void Net9_app()
    {
        // .NET 9 has no host build of its own: the tool's net8 build runs inside the .NET 9 runtime.
        var result = ConsoleRunner.Run(Net9App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Count()",
            "Environment.Version.Major",
            "Get<IGreeter>().Greet(\"nine\")",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("=> 2", result.Output);
        Assert.Contains("=> 9", result.Output);
        Assert.Contains("=> \"Hi, nine!\"", result.Output);
    }

    [Fact]
    public void Net10_app_that_ships_a_newer_roslyn_than_the_tool()
    {
        // The reverse of the .NET 7 case: the app's Roslyn (5.x) is newer than the tool's (4.11).
        var result = ConsoleRunner.Run(Net10App,
        [
            "db.Database.EnsureCreated()",
            "var ada = db.Users.First(u => u.Name == \"Ada\")",
            "Environment.Version.Major",
            "typeof(Microsoft.CodeAnalysis.SyntaxTree).Assembly.GetName().Version",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("=> User { Id = 1", result.Output);
        Assert.Contains("=> 10", result.Output);
        Assert.Contains("=> 5.0.0.0", result.Output); // the app's own Roslyn, not the tool's
        Assert.DoesNotContain("FileLoadException", result.Output);
    }

    [Fact]
    public void Net10_app_in_sandbox_mode()
    {
        // Sandbox drives EF Core through reflection; check it against EF Core 10.
        var result = ConsoleRunner.Run(Net10App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Add(new User { Email = \"x@y.z\", Name = \"X\" }); db.SaveChanges(); throw new Exception(\"after save\");",
            "db.Users.Local.Count",
            "exit",
        ], "--sandbox");

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("(dev, sandbox)>", result.Output);
        Assert.Contains("undid this line's database changes and cleared AppDbContext's tracked entities", result.Output);
        Assert.Contains("=> 0", result.Output);
        Assert.Contains("Sandbox: rolled back all database changes.", result.Output);
    }

    [Fact]
    public void Net7_app_that_ships_its_own_roslyn()
    {
        // Regression: a net8-only host (System.Runtime 8.0) and a clashing Microsoft.CodeAnalysis.
        var result = ConsoleRunner.Run(Net7App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.Count()",
            "typeof(Microsoft.CodeAnalysis.SyntaxTree).Assembly.GetName().Version",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("=> 2", result.Output);
        Assert.Contains("=> 4.0.0.0", result.Output); // the app's own Roslyn is still the one the prompt sees
        Assert.DoesNotContain("FileLoadException", result.Output);
    }

    [Fact]
    public void Worker_app_without_ef_core()
    {
        var result = ConsoleRunner.Run(WorkerApp,
        [
            "Get<IClock>().Today.Year",
            "Get<IConfiguration>()[\"Name\"]",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("No DbContext registered", result.Output);
        Assert.Contains("=> 2026", result.Output);
        Assert.Contains("=> \"worker\"", result.Output);
        Assert.DoesNotContain("Hosted services must not start", result.Output);
    }

    [Fact]
    public void Environment_argument_boots_production()
    {
        var result = ConsoleRunner.Run(Net8App, ["exit"], "production");

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("SampleApp (Production)", result.Output);
        Assert.Contains("PRODUCTION", result.Output);
    }

    [Fact]
    public void Reload_rebuilds_and_starts_a_fresh_console()
    {
        var result = ConsoleRunner.Run(Net8App, ["reload!", "exit"]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("Reloading...", result.Output);
        Assert.Equal(2, result.Output.Split("dotnet console for SampleApp").Length - 1);
    }

    [Fact]
    public void Sandbox_rolls_back_everything_on_exit()
    {
        var database = Path.Combine(Path.GetTempPath(), $"dotnet-console-sandbox-{Guid.NewGuid():N}.db");
        try
        {
            var setup = ConsoleRunner.RunOnDatabase(database, Net8App, ["db.Database.EnsureCreated()", "exit"]);
            Assert.True(setup.ExitCode == 0, setup.ToString());

            var sandboxed = ConsoleRunner.RunOnDatabase(database, Net8App,
            [
                "db.Users.Add(new User { Email = \"temp@example.com\", Name = \"Temp\" }); db.SaveChanges()",
                "db.Users.Count()",                                                           // 3: sees its own change
                "db.Users.Add(new User { Id = 1, Email = \"dup\", Name = \"Dup\" }); db.SaveChanges()", // fails
                "db.ChangeTracker.Clear()",
                "db.Users.Count()",                                                           // still 3: only the failed line was undone
                "db.Posts.ExecuteDelete()",
                "exit",
            ], "--sandbox");

            Assert.True(sandboxed.ExitCode == 0, sandboxed.ToString());
            Assert.Contains("(dev, sandbox)>", sandboxed.Output);
            Assert.Contains("Sandbox: changes through AppDbContext are rolled back", sandboxed.Output);
            Assert.Equal(["=> 1", "=> 3", "=> null", "=> 3"], ResultLines(sandboxed.Output).Take(4));
            Assert.Contains("UNIQUE constraint failed", sandboxed.Output);
            Assert.Contains("Sandbox: rolled back all database changes.", sandboxed.Output);

            var after = ConsoleRunner.RunOnDatabase(database, Net8App,
                ["db.Users.Count() * 100 + db.Posts.Count()", "exit"], "--no-build");

            Assert.True(after.ExitCode == 0, after.ToString());
            Assert.Contains("=> 202", after.Output); // 2 users, 2 posts: as before the sandbox
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(database)!, Path.GetFileName(database) + "*"))
            {
                try { File.Delete(file); } catch { /* best effort */ }
            }
        }
    }

    [Fact]
    public void Sandbox_stops_the_console_when_code_commits_its_transaction()
    {
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "db.Items.Add(new Item { Name = \"kept\" }); db.SaveChanges()",
                "db.Database.CommitTransaction()",
                "db.Items.Add(new Item { Name = \"never\" }); db.SaveChanges()",
                "exit",
            ], "--sandbox");

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("Sandbox ended: code in this line committed or rolled back", result.Output);
            Assert.DoesNotContain("rolled back all database changes", result.Output);

            // The commit really happened (nothing can undo it), but the console stopped before the next line.
            var after = ConsoleRunner.RunOnDatabase(database, SandboxApp, ["string.Join(\",\", db.Items.Select(i => i.Name))", "exit"], "--no-build");
            Assert.Contains("=> \"kept\"", after.Output);
        });
    }

    [Fact]
    public void Sandbox_covers_contexts_made_by_a_factory_a_new_scope_or_new()
    {
        // Regression: a context from IDbContextFactory had its own connection, so its writes were really saved.
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "Get<FactoryImporter>().Import(\"factory\")",
                "var scope = Get<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>().CreateScope(); var other = (ShopDb)scope.ServiceProvider.GetService(typeof(ShopDb))!; other.Items.Add(new Item { Name = \"scope\" }); other.SaveChanges()",
                "using (var made = new ShopDb((DbContextOptions<ShopDb>)Get(typeof(DbContextOptions<ShopDb>)))) { made.Items.Add(new Item { Name = \"new\" }); made.SaveChanges(); }",
                "Get<FactoryImporter>().Import(\"failed\"); throw new Exception(\"after the factory saved\");",
                "string.Join(\",\", db.Items.OrderBy(i => i.Id).Select(i => i.Name))",
                "exit",
            ], "--sandbox");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Contains("including contexts the app makes later", result.Output);
            Assert.Contains("=> \"factory,scope,new\"", result.Output); // all in one transaction; the failed line undid its own
            Assert.Contains("Sandbox: rolled back all database changes.", result.Output);

            var after = ConsoleRunner.RunOnDatabase(database, SandboxApp, ["db.Items.Count()", "exit"], "--no-build");
            Assert.Equal(["=> 0"], ResultLines(after.Output));
        });
    }

    [Fact]
    public void Sandbox_refuses_writes_from_a_context_it_cannot_join()
    {
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "var cs = db.Database.GetConnectionString();",
                "class Other(string cs) : DbContext { protected override void OnConfiguring(DbContextOptionsBuilder o) => o.UseSqlite(cs); public DbSet<Item> Items => Set<Item>(); }",
                "var outside = new Other(cs!);",
                "outside.Items.Count()",
                "outside.Items.Add(new Item { Name = \"escaped\" }); outside.SaveChanges()",
                "outside.Database.ExecuteSqlRaw(\"INSERT INTO Items (Name) VALUES ('raw')\")",
                "exit",
            ], "--sandbox");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal(["=> 0"], ResultLines(result.Output)); // reads still work
            Assert.Equal(2, result.Output.Split("Not written: Other has its own database connection, outside the sandbox").Length - 1);

            var after = ConsoleRunner.RunOnDatabase(database, SandboxApp, ["db.Items.Count()", "exit"], "--no-build");
            Assert.Equal(["=> 0"], ResultLines(after.Output));
        });
    }

    [Fact]
    public void Sandbox_leaves_a_context_on_another_database_alone_and_refuses_its_writes()
    {
        // Same context type, a tenant's database: it must read its own data, not the sandbox's.
        WithDatabase(database =>
        {
            var tenant = database + ".tenant.db";
            var open = $"var t = new ShopDb(new DbContextOptionsBuilder<ShopDb>().UseSqlite(\"Data Source={tenant.Replace("\\", "\\\\")}\").Options);";
            var setup = ConsoleRunner.RunOnDatabase(database, SandboxApp, [open, "t.Database.EnsureCreated(); t.Items.Add(new Item { Name = \"tenant row\" }); t.SaveChanges()", "exit"], "--no-build");
            Assert.True(setup.ExitCode == 0, setup.ToString());

            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "db.Items.Add(new Item { Name = \"main row\" }); db.SaveChanges()",
                open,
                "string.Join(\",\", t.Items.Select(i => i.Name))",
                "t.Items.Add(new Item { Name = \"tenant write\" }); t.SaveChanges()",
                "exit",
            ], "--no-build", "--sandbox");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Contains("=> \"tenant row\"", result.Output);
            Assert.DoesNotContain("main row,", result.Output);
            Assert.Contains("Not written: ShopDb has its own database connection, outside the sandbox", result.Output);
        });
    }

    [Fact]
    public void Sandbox_stops_when_a_factory_context_commits_the_shared_transaction()
    {
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "using (var c = Get<IDbContextFactory<ShopDb>>().CreateDbContext()) { c.Items.Count(); c.Database.CommitTransaction(); }",
                "db.Items.Add(new Item { Name = \"never\" }); db.SaveChanges()",
                "exit",
            ], "--sandbox");

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("Sandbox ended: code in this line committed or rolled back the sandbox transaction of ShopDb.", result.Output);

            var after = ConsoleRunner.RunOnDatabase(database, SandboxApp, ["db.Items.Count()", "exit"], "--no-build");
            Assert.Equal(["=> 0"], ResultLines(after.Output));
        });
    }

    [Fact]
    public void Sandbox_refuses_a_retrying_execution_strategy_up_front()
    {
        var result = ConsoleRunner.Run(SandboxApp, ["exit"], "production", "--sandbox");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--sandbox can't run with ShopDb: its database retries failed commands", result.Output);
        Assert.DoesNotContain("sandbox)>", result.Output);
    }

    [Fact]
    public void Sandbox_failed_line_clears_entities_it_saved_and_explains_nested_transactions()
    {
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "db.Items.Add(new Item { Name = \"ghost\" }); db.SaveChanges(); throw new Exception(\"later step failed\");",
                "db.Items.Local.Count * 10 + db.Items.Count()",
                "Get<ItemImporter>().Import(\"x\")",
                "exit",
            ], "--sandbox", "--no-build");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Contains("undid this line's database changes and cleared ShopDb's tracked entities", result.Output);
            Assert.Equal(["=> 0"], ResultLines(result.Output));
            Assert.Contains("starts its own transaction, and EF Core can't nest one", result.Output);
        });
    }

    [Fact]
    public void Sandbox_on_sqlite_does_not_lock_out_other_writers_until_it_uses_the_database()
    {
        WithDatabase(database =>
        {
            // Another connection writes while the sandbox is open but hasn't touched the database yet.
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "using (var other = new Microsoft.Data.Sqlite.SqliteConnection(db.Database.GetConnectionString())) { other.Open(); var command = other.CreateCommand(); command.CommandTimeout = 2; command.CommandText = \"insert into Items (Name) values ('outside')\"; command.ExecuteNonQuery(); }",
                "db.Items.Count()",
                "exit",
            ], "--sandbox", "--no-build");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.DoesNotContain("locked", result.Output);
            Assert.Equal(["=> 1"], ResultLines(result.Output));
        });
    }

    /// <summary>A SandboxApp database with its tables created, deleted afterwards.</summary>
    [Fact]
    public void Production_asks_before_each_line_that_writes()
    {
        WithDatabase(database =>
        {
            // Answers are read from the next input line, like a person typing them.
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "db.Items.Add(new Item { Name = \"one\" }); db.SaveChanges()",
                "no",
                "db.Items.Count()",
                "db.SaveChanges()",
                "yes",
                "db.SaveChanges()",                                     // nothing left to save: no question
                "db.Items.Where(i => i.Name == \"one\").ExecuteDelete()",
                "n",
                "db.Database.ExecuteSqlRaw(\"UPDATE Items SET Name = 'raw'\")",
                "",
                // A second DbContext from a new scope, not one the console made: still asked about.
                "var other = (ShopDb)Get<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>().CreateScope().ServiceProvider.GetService(typeof(ShopDb))!; other.Items.Add(new Item { Name = \"svc\" }); other.SaveChanges()",
                "y",
                "for (var i = 0; i < 3; i++) { db.Items.Add(new Item { Name = \"loop\" }); db.SaveChanges(); }",
                "yes",                                                  // one yes for the whole line
                "db.Database.EnsureDeleted()",                          // SQLite deletes the file: no SQL to catch
                "no",
                "string.Join(\",\", db.Items.OrderBy(i => i.Id).Select(i => i.Name))",
                "exit",
            ], "production");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Contains("PRODUCTION: this console uses the app's production settings and database.", result.Output);
            Assert.Contains("Production: save to the database through ShopDb? 1 added, 0 changed, 0 deleted.", result.Output);
            Assert.Contains("Production: run this SQL?", result.Output);
            Assert.Contains("UPDATE Items SET Name = 'raw'", result.Output);
            Assert.Contains("Production: this line calls EnsureDeleted, which deletes the whole database.", result.Output);
            Assert.Equal(4, Count(result.Output, "Not written: you didn't answer yes."));
            Assert.Equal(1, Count(result.Output, "The changes are still tracked in memory"));
            Assert.Equal(7, Count(result.Output, "Type yes to go ahead:"));
            Assert.Equal(["=> 0", "=> 1", "=> 0", "=> 1", "=> \"one,svc,loop,loop,loop\""], ResultLines(result.Output).Where(l => !l.StartsWith("=> ShopDb")));
        });

        static int Count(string text, string part) => text.Split(part).Length - 1;
    }

    [Fact]
    public void Production_with_no_confirm_or_sandbox_does_not_ask()
    {
        WithDatabase(database =>
        {
            string[] lines = ["db.Items.Add(new Item { Name = \"x\" }); db.SaveChanges()", "db.Items.Count()", "exit"];

            var noConfirm = ConsoleRunner.RunOnDatabase(database, SandboxApp, lines, "production", "--no-confirm");
            Assert.True(noConfirm.ExitCode == 0, noConfirm.ToString());
            Assert.Contains("--no-confirm: writes are NOT confirmed.", noConfirm.Output);
            Assert.DoesNotContain("Type yes to go ahead:", noConfirm.Output);
            Assert.Equal(["=> 1", "=> 1"], ResultLines(noConfirm.Output));

            var development = ConsoleRunner.RunOnDatabase(database, SandboxApp, lines, "--no-build");
            Assert.DoesNotContain("PRODUCTION", development.Output);
            Assert.DoesNotContain("Type yes to go ahead:", development.Output);
            Assert.Equal(["=> 1", "=> 2"], ResultLines(development.Output));
        });
    }

    [Fact]
    public void Projections_print_quoted_values_nested_lists_and_sql_as_lines()
    {
        var result = ConsoleRunner.Run(Net8App,
        [
            "db.Database.EnsureCreated()",
            "db.Users.OrderBy(u => u.Id).Select(u => new { u.Name, Bio = (string)null, Titles = u.Posts.Select(p => p.Title).ToList() }).First()",
            "db.Users.Where(u => u.Id > 1).ToQueryString()",
            "exit",
        ]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Matches(@"=> \{ Name = ""[^""]+"", Bio = null, Titles = \[(""[^""]*""(, )?)*\] \}", result.Output);
        Assert.DoesNotContain("List`1", result.Output);
        Assert.Matches(@"=> """"""\r?\n   SELECT .*\r?\n   FROM ""Users""", result.Output);
    }

    [Fact]
    public void Exit_leaves_even_in_the_middle_of_an_unfinished_statement()
    {
        var result = ConsoleRunner.Run(Net8App, ["db.Users.Count(", "Get<System.Text.StringBuilder>()", "exit", "Console.WriteLine(\"after exit\")"]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("Left without running the unfinished statement: db.Users.Count( Get<System.Text.StringBuilder>()", result.Output);
        Assert.DoesNotContain("CS1026", result.Output);
        Assert.DoesNotContain("\nafter exit", result.Output); // echoed as input, never run
    }

    [Fact]
    public void Piped_input_is_echoed_one_line_per_prompt_and_ends_with_a_newline()
    {
        var result = ConsoleRunner.Run(Net8App, ["if (true)", "{", "    Console.WriteLine(\"inside\");", "}", "exit"]);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("SampleApp(dev)> if (true)\n", result.Output.Replace("\r\n", "\n"));
        Assert.Contains("..> {\n", result.Output.Replace("\r\n", "\n"));
        Assert.EndsWith("SampleApp(dev)> exit\n", result.Output.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Failed_lines_show_their_timing_and_the_banner_shows_aliases_on_one_row()
    {
        var result = ConsoleRunner.Run(Net8App, ["int.Parse(\"nope\")", "exit"]);

        var lines = result.Output.Replace("\r\n", "\n").Split('\n');
        var error = Array.FindIndex(lines, l => l.StartsWith("FormatException"));
        Assert.True(error >= 0, result.ToString());
        Assert.Matches(@"^\(\d+\.\dms\)$", lines[error + 1]);
        Assert.Contains("  db, appDbContext  SampleApp.Data.AppDbContext", result.Output);
    }

    [Fact]
    public void Sandbox_says_it_undid_a_failed_line_that_wrote_only_through_another_context()
    {
        WithDatabase(database =>
        {
            var result = ConsoleRunner.RunOnDatabase(database, SandboxApp,
            [
                "Get<FactoryImporter>().Import(\"x\"); throw new Exception(\"after factory save\");",
                "int.Parse(\"nope\")", // fails without writing: no undo message
                "exit",
            ], "--sandbox");

            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.Equal(1, result.Output.Split("Sandbox: undid this line's database changes.").Length - 1);
        });
    }

    private static void WithDatabase(Action<string> test)
    {
        var database = Path.Combine(Path.GetTempPath(), $"dotnet-console-sandbox-{Guid.NewGuid():N}.db");
        try
        {
            var setup = ConsoleRunner.RunOnDatabase(database, SandboxApp, ["db.Database.EnsureCreated()", "exit"]);
            Assert.True(setup.ExitCode == 0, setup.ToString());
            test(database);
        }
        finally
        {
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(database)!, Path.GetFileName(database) + "*"))
            {
                try { File.Delete(file); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>The `=> value` lines, in order.</summary>
    private static List<string> ResultLines(string output) =>
        output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("=> ", StringComparison.Ordinal)) // not echoed code with a lambda
            .ToList();

    [Fact]
    public void Sandbox_refuses_to_start_without_a_db_context()
    {
        var result = ConsoleRunner.Run(WorkerApp, ["exit"], "--sandbox");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--sandbox needs a DbContext", result.Output);
        Assert.DoesNotContain("(dev, sandbox)>", result.Output);
    }

    [Fact]
    public void Outside_a_project_it_explains_what_to_do()
    {
        var empty = Directory.CreateTempSubdirectory("dotnet-console-empty-").FullName;
        try
        {
            var result = ConsoleRunner.Run(empty, []);

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("No .csproj or .sln found", result.Output);
        }
        finally
        {
            Directory.Delete(empty);
        }
    }
}
