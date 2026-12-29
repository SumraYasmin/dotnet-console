using System.Diagnostics;
using System.Transactions;
using DotnetConsole.Host;

namespace DotnetConsole.Tests;

public class WriteTallyTests
{
    [Theory]
    [InlineData(1, 0, false, false, null, "Wrote 1 row to the database.")]
    [InlineData(3, 0, false, false, null, "Wrote 3 rows to the database.")]
    [InlineData(1, 0, false, false, 1, null)]                 // `=> 1` already says it
    [InlineData(2, 0, false, false, 1, "Wrote 2 rows to the database.")]
    [InlineData(0, 0, false, false, null, null)]
    [InlineData(1, 0, true, false, null, "Wrote 1 row before the line failed. That is saved.")]
    [InlineData(1, 0, false, true, null, "Wrote 1 row; the sandbox rolls that back when you leave.")]
    [InlineData(1, 0, true, true, null, null)]                // the sandbox says it undid the line
    [InlineData(0, 2, false, false, null, "Wrote 2 rows in a transaction that isn't committed yet.")]
    public void Says_what_the_line_wrote(int written, int uncommitted, bool failed, bool sandbox, object? shown, string? note) =>
        Assert.Equal(note, WriteTally.Describe(written, uncommitted, failed, sandbox, shown));

    [Theory]
    [InlineData("UPDATE Users SET Name = 'x'", true)]
    [InlineData("SET NOCOUNT OFF\nDELETE FROM Users", true)]
    [InlineData("WITH old AS (SELECT 1) DELETE FROM Users", true)]
    [InlineData("EXEC dbo.Archive", true)]
    [InlineData("CREATE TABLE T (Id int REFERENCES U ON DELETE CASCADE)", false)]
    [InlineData("DROP TABLE T", false)]
    [InlineData(null, false)]
    public void Only_statements_that_change_rows_are_counted(string? sql, bool counted) =>
        Assert.Equal(counted, WriteTally.LooksLikeRowChange(sql));

    [Fact]
    public void Each_line_reports_its_own_uncommitted_rows_and_the_commit_reports_them_all()
    {
        using var ef = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        using var tally = WriteTally.Start(sandbox: false);
        using (var scope = new TransactionScope())
        {
            foreach (var _ in new[] { 1, 2 })
            {
                tally.BeforeLine();
                ef.Write("Microsoft.EntityFrameworkCore.Update.SaveChangesCompleted", new Saved(1));
                Assert.Equal("Wrote 1 row in a transaction that isn't committed yet.", tally.Note(failed: false, shown: null));
            }

            tally.BeforeLine();
            Assert.Null(tally.Note(failed: false, shown: null));
            scope.Complete();
        }

        Assert.Equal("Wrote 2 rows to the database.", tally.Note(failed: false, shown: null));
    }

    // The shape of EF Core's SaveChangesCompletedEventData, as far as the tally reads it.
    private sealed record Saved(int EntitiesSavedCount);

    [Theory]
    [InlineData(true, "Wrote 2 rows to the database.")]
    [InlineData(false, null)]
    public void Rows_in_a_TransactionScope_count_once_it_completes(bool complete, string? after)
    {
        using var ef = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        using var tally = WriteTally.Start(sandbox: false);
        tally.BeforeLine();

        using (var scope = new TransactionScope())
        {
            ef.Write("Microsoft.EntityFrameworkCore.Update.SaveChangesCompleted", new Saved(2));
            Assert.Equal("Wrote 2 rows in a transaction that isn't committed yet.", tally.Note(failed: false, shown: null));
            if (complete) scope.Complete();
        }

        Assert.Equal(after, tally.Note(failed: false, shown: null));
    }
}
