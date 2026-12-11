using DotnetConsole.Host;

namespace DotnetConsole.Tests;

public class PrinterTests
{
    public class Order
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public Customer? Customer { get; set; }
        public List<string> Lines { get; set; } = [];
    }

    public class Customer
    {
        public string Name { get; set; } = "";
    }

    public enum Status { Open }

    [Fact]
    public void Scalars_print_like_literals()
    {
        Assert.Equal("null", Printer.Format(null));
        Assert.Equal("\"a \\\"b\\\"\\n\"", Printer.Format("a \"b\"\n"));
        Assert.Equal("true", Printer.Format(true));
        Assert.Equal("1.5", Printer.Format(1.5m));
        Assert.Equal("Status.Open", Printer.Format(Status.Open));
        Assert.Equal("2026-01-02 03:04:05 UTC", Printer.Format(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
    }

    [Fact]
    public void Objects_show_their_properties_without_expanding_relations()
    {
        var order = new Order { Id = 7, Code = "A1", Customer = new Customer { Name = "Ada" }, Lines = ["x", "y"] };

        Assert.Equal("Order { Id = 7, Code = \"A1\", Customer = Customer {...}, Lines = [2 items] }", Printer.Format(order));
    }

    [Fact]
    public void Short_lists_print_on_one_line()
    {
        Assert.Equal("[1, 2, 3]", Printer.Format(new[] { 1, 2, 3 }));
        Assert.Equal("[]", Printer.Format(Array.Empty<int>()));
    }

    [Fact]
    public void Long_sequences_are_cut_off()
    {
        var text = Printer.Format(Enumerable.Range(1, 1000));

        Assert.Contains("... (showing first 50)", text);
        Assert.DoesNotContain("51", text);
    }

    [Fact]
    public void Anonymous_objects_and_records_use_their_own_text()
    {
        Assert.Equal("{ Title = Hello }", Printer.Format(new { Title = "Hello" }));
    }

    [Fact]
    public async Task Task_results_are_unwrapped()
    {
        Assert.Equal(42, Printer.TaskResult(Task.FromResult(42)));
        Assert.IsType<Printer.NoResult>(Printer.TaskResult(Task.CompletedTask));

        static async Task<string> Later() { await Task.Yield(); return "done"; }
        var task = Later();
        await task;
        Assert.Equal("done", Printer.TaskResult(task));
    }

    [Fact]
    public void Exceptions_show_the_whole_chain()
    {
        var ex = new InvalidOperationException("outer", new ArgumentException("inner"));

        Assert.Equal($"InvalidOperationException: outer{Environment.NewLine}  ---> ArgumentException: inner", Printer.Describe(ex));
    }
}
