using DotnetConsole.Host;

namespace DotnetConsole.Tests;

public class ProductionGuardTests
{
    [Theory]
    [InlineData("Production", true)]
    [InlineData("production", true)]
    [InlineData("Development", false)]
    [InlineData("Staging", false)]
    public void Only_production_is_guarded(string environment, bool expected) =>
        Assert.Equal(expected, ProductionGuard.IsProduction(environment));

    [Theory]
    [InlineData("SELECT * FROM \"Users\"", false)]
    [InlineData("SELECT \"u\".\"UpdatedAt\", \"u\".\"Deleted\" FROM \"Users\" AS \"u\"", false)]
    [InlineData("DELETE FROM \"Users\" WHERE \"Id\" = 1", true)]
    [InlineData("  update Users set Name = 'x'", true)]
    [InlineData("SET NOCOUNT ON;\nINSERT INTO [Users] ([Name]) VALUES (@p0);", true)]
    [InlineData("SELECT 1; DROP TABLE Users", true)]
    [InlineData("CREATE TABLE \"Items\" (\"Id\" INTEGER)", true)]
    [InlineData("EXEC dbo.Cleanup", true)]
    public void Recognises_write_statements(string sql, bool expected) =>
        Assert.Equal(expected, ProductionGuard.LooksLikeWrite(sql));

    [Theory]
    [InlineData(Source.LinqQuery, "SELECT * FROM Users", false)]
    [InlineData(Source.LinqQuery, "DELETE FROM Users", true)] // FromSqlRaw with a write in it
    [InlineData(Source.ValueGenerator, "SELECT NEXT VALUE FOR [Seq]", false)]
    [InlineData(Source.SaveChanges, "INSERT INTO Users VALUES (1)", false)] // asked about in SaveChangesStarting
    [InlineData(Source.ExecuteDelete, "DELETE FROM Users", true)]
    [InlineData(Source.ExecuteUpdate, "UPDATE Users SET Name = 'x'", true)]
    [InlineData(Source.ExecuteSqlRaw, "SELECT 1", true)] // ExecuteSql is for writes: always ask
    [InlineData(Source.Migrations, "CREATE TABLE x (id int)", true)]
    [InlineData(Source.Unknown, "SELECT 1", false)]
    [InlineData(Source.Unknown, "DROP DATABASE shop", true)]
    public void Asks_about_commands_that_write(Source source, string sql, bool asks)
    {
        var question = ProductionGuard.CommandQuestion(new CommandPayload(source, sql));
        Assert.Equal(asks, question is not null);
        if (asks) Assert.Contains(sql, question);
    }

    [Theory]
    [InlineData("db.Database.EnsureDeleted()", true)]
    [InlineData("await db.Database.EnsureDeletedAsync()", true)]
    [InlineData("db.Database.EnsureCreated()", false)]
    [InlineData("db.Users.Count()", false)]
    public void Asks_before_a_line_that_deletes_the_database(string code, bool asks) =>
        Assert.Equal(asks, ProductionGuard.CodeQuestion(code) is not null);

    [Fact]
    public void Old_ef_core_without_a_command_source_is_judged_by_its_sql()
    {
        Assert.Null(ProductionGuard.CommandQuestion(new OldCommandPayload("SELECT 1")));
        Assert.NotNull(ProductionGuard.CommandQuestion(new OldCommandPayload("DELETE FROM Users")));
    }

    [Fact]
    public void Long_sql_is_cut_short_in_the_question()
    {
        var question = ProductionGuard.CommandQuestion(new CommandPayload(Source.ExecuteSqlRaw, "UPDATE t SET x = '" + new string('a', 2000) + "'"))!;
        Assert.True(question.Length < 700, question.Length.ToString());
        Assert.EndsWith(" ...", question);
    }

    [Fact]
    public void Save_question_counts_the_changes()
    {
        var context = new FakeContext("Added", "Added", "Modified", "Deleted", "Unchanged");
        Assert.Equal("Production: save to the database through FakeContext? 2 added, 1 changed, 1 deleted.",
            ProductionGuard.SaveQuestion(new SavePayload(context)));
    }

    [Fact]
    public void Save_with_nothing_to_save_is_not_asked_about() =>
        Assert.Null(ProductionGuard.SaveQuestion(new SavePayload(new FakeContext("Unchanged"))));

    [Fact]
    public void Save_question_without_counts_when_they_cant_be_read() =>
        Assert.Equal("Production: save to the database through Object?", ProductionGuard.SaveQuestion(new SavePayload(new object())));

    [Theory]
    [InlineData("Data Source=a.db", "Data Source=a.db", true)]
    [InlineData("Server=x;Database=Shop;User Id=sa", "server=x; database=Shop; user id=sa", true)]
    [InlineData("Server=x;Database=Shop", "Database=Shop;Server=x", true)]
    [InlineData("Server=x;Database=Shop", "Server=x;Database=Tenant1", false)]
    [InlineData("Data Source=a.db", "Data Source=b.db", false)]
    [InlineData(null, "Data Source=a.db", false)]
    public void Sandbox_matches_contexts_on_the_same_database(string? a, string? b, bool same) =>
        Assert.Equal(same, Sandbox.SameDatabase(a, b));

    private const string SaveEvent = "Microsoft.EntityFrameworkCore.Update.SaveChangesStarting";
    private const string CommandEvent = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";

    private static void Raise(ProductionGuard guard, string name, object payload) =>
        ((IObserver<KeyValuePair<string, object?>>)guard).OnNext(new(name, payload));

    private static readonly SavePayload OneAdded = new(new FakeContext("Added"));

    [Fact]
    public void Writes_between_lines_are_declined_without_asking()
    {
        var asked = 0;
        using var guard = ProductionGuard.Start(() => { asked++; return "yes"; });

        var declined = Assert.Throws<WriteDeclinedException>(() => Raise(guard, SaveEvent, OneAdded));
        Assert.Contains("background task", declined.Message);
        Assert.Equal(0, asked);

        // Reads between lines are fine.
        Raise(guard, CommandEvent, new CommandPayload(Source.LinqQuery, "SELECT 1"));
    }

    [Fact]
    public void A_yes_lasts_for_the_rest_of_its_line_only()
    {
        var answers = new Queue<string?>(["yes", "no"]);
        using var guard = ProductionGuard.Start(() => answers.Dequeue());

        guard.BeforeLine("db.SaveChanges()", CancellationToken.None);
        Raise(guard, SaveEvent, OneAdded);
        Raise(guard, CommandEvent, new CommandPayload(Source.ExecuteDelete, "DELETE FROM Users")); // same line: no question
        guard.AfterLine();

        guard.BeforeLine("db.SaveChanges()", CancellationToken.None);
        Assert.Throws<WriteDeclinedException>(() => Raise(guard, SaveEvent, OneAdded));
        guard.AfterLine();

        Assert.Empty(answers);
    }

    [Theory]
    [InlineData(null)]   // Ctrl+D
    [InlineData("")]     // just Enter
    [InlineData("n")]
    [InlineData("yes please")]
    public void Anything_but_yes_declines(string? answer)
    {
        using var guard = ProductionGuard.Start(() => answer);
        guard.BeforeLine("db.SaveChanges()", CancellationToken.None);
        var declined = Assert.Throws<WriteDeclinedException>(() => Raise(guard, SaveEvent, OneAdded));
        Assert.True(declined.FromSaveChanges);
    }

    [Fact]
    public void Yes_after_ctrl_c_still_declines()
    {
        using var cancelled = new CancellationTokenSource();
        using var guard = ProductionGuard.Start(() => { cancelled.Cancel(); return "yes"; });
        guard.BeforeLine("db.SaveChanges()", cancelled.Token);
        var declined = Assert.Throws<WriteDeclinedException>(() => Raise(guard, SaveEvent, OneAdded));
        Assert.Contains("cancelled", declined.Message);
    }

    [Fact]
    public void Ensure_deleted_is_asked_about_before_the_line_runs()
    {
        using var guard = ProductionGuard.Start(() => "no");
        Assert.Throws<WriteDeclinedException>(() => guard.BeforeLine("db.Database.EnsureDeleted()", CancellationToken.None));
        guard.AfterLine();
    }

    // Shapes of EF Core's CommandEventData and DbContextEventData, as the guard reads them.
    public enum Source { Unknown, LinqQuery, SaveChanges, Migrations, FromSqlQuery, ExecuteSqlRaw, ValueGenerator, ExecuteDelete, ExecuteUpdate }
    public sealed record FakeCommand(string CommandText);
    public sealed record CommandPayload(Source CommandSource, FakeCommand Command)
    {
        public CommandPayload(Source source, string sql) : this(source, new FakeCommand(sql)) { }
    }
    public sealed record OldCommandPayload(FakeCommand Command)
    {
        public OldCommandPayload(string sql) : this(new FakeCommand(sql)) { }
    }
    public sealed record SavePayload(object Context);
    public sealed record FakeEntry(string State);

    public sealed class FakeTracker(string[] states)
    {
        public IEnumerable<FakeEntry> Entries() => states.Select(s => new FakeEntry(s));
        public IEnumerable<FakeEntry> Entries<T>() => []; // EF Core has both; the guard must pick this one's sibling
    }

    public sealed class FakeContext(params string[] states)
    {
        public FakeTracker ChangeTracker { get; } = new(states);
    }
}
