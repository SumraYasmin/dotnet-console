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
