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

        Assert.Equal("Order { Id = 7, Code = \"A1\", Customer = Customer {...}, Lines = [\"x\", \"y\"] }", Printer.Format(order));
    }

    [Fact]
    public void Lists_inside_objects_show_short_lists_of_values_and_summarise_the_rest()
    {
        Assert.Equal("{ L = [] }", Printer.Format(new { L = new List<int>() }));
        Assert.Equal("{ L = [1, null, \"a\"] }", Printer.Format(new { L = new List<object?> { 1, null, "a" } }));
        Assert.Equal("{ L = [11 items] }", Printer.Format(new { L = Enumerable.Range(1, 11).ToList() }));
        Assert.Equal("{ L = [1 item] }", Printer.Format(new { L = new List<string> { new('x', 100) } }));
        Assert.Equal("{ L = [2 items] }", Printer.Format(new { L = new List<Customer> { new(), new() } }));
        Assert.Equal("{ L = [...] }", Printer.Format(new { L = Enumerable.Range(1, 3) })); // never enumerated
        Assert.Equal("{ D = {1 entry} }", Printer.Format(new { D = new Dictionary<string, int> { ["a"] = 1 } }));
    }

    [Fact]
    public void Text_with_line_breaks_prints_as_lines_in_a_raw_string()
    {
        var n = Environment.NewLine;
        Assert.Equal($"\"\"\"{n}   SELECT 1{n}{n}   FROM t{n}   \"\"\"", Printer.Format("SELECT 1\r\n\nFROM t"));
        Assert.Equal($"\"\"\"\"{n}   a \"\"\" b{n}   c{n}   \"\"\"\"", Printer.Format("a \"\"\" b\nc"));
        Assert.Equal("[\"a\\nb\"]", Printer.Format(new[] { "a\nb" })); // inside a list: still one line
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
    public void Anonymous_objects_and_records_print_like_entities()
    {
        Assert.Equal("{ Title = \"Hello\", Done = false, Note = null, Empty = \"\" }",
            Printer.Format(new { Title = "Hello", Done = false, Note = (string?)null, Empty = "" }));
        Assert.Equal("Point { Name = null, Tags = [\"a\"] }", Printer.Format(new Point(null, ["a"])));
        Assert.Equal("{ Inner = { X = 1, P = Point { Name = \"p\", Tags = [] } } }",
            Printer.Format(new { Inner = new { X = 1, P = new Point("p", []) } }));
        Assert.Equal("[{ A = 1 }, { A = 2 }]", Printer.Format(new[] { new { A = 1 }, new { A = 2 } }));
    }

    [Fact]
    public void Hand_written_ToString_is_kept()
    {
        Assert.Equal("labelled", Printer.Format(new Labelled()));
        Assert.Equal("{ L = labelled }", Printer.Format(new { L = new Labelled() }));
    }

    [Fact]
    public void A_record_that_hides_members_from_its_text_keeps_hiding_them()
    {
        Assert.Equal("Login { User = ada }", Printer.Format(new Login("ada", "secret")));
        Assert.DoesNotContain("secret", Printer.Format(new { L = new Login("ada", "secret") }));
        Assert.DoesNotContain("secret", Printer.Format(new AdminLogin("ada", "secret", 1)));
    }

    [Fact]
    public void Nested_data_stops_after_a_few_levels()
    {
        var deep = new Chain(1, new Chain(2, new Chain(3, new Chain(4, null))));
        Assert.Equal("Chain { Level = 1, Next = Chain { Level = 2, Next = Chain { Level = 3, Next = Chain {...} } } }", Printer.Format(deep));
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

public record Point(string? Name, List<string> Tags);

public record Chain(int Level, Chain? Next);

public class Labelled
{
    public int Id { get; set; }
    public override string ToString() => "labelled";
}

public record Login(string User, string Password)
{
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("User = ").Append(User);
        return true;
    }
}

public record AdminLogin(string User, string Password, int Level) : Login(User, Password);
