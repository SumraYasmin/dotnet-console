using System.Text;
using DotnetConsole.Editing;

namespace DotnetConsole.Tests;

public class LineEditorTests
{
    /// <summary>A terminal that replays keys and keeps a simple model of the cursor.</summary>
    private sealed class FakeTerminal(int width = 80, int height = 100) : ITerminal
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new();
        public StringBuilder Output { get; } = new();

        public int Width => width;
        public int Height => height;
        public int CursorLeft { get; private set; }
        public int CursorTop { get; private set; }
        public bool TreatControlCAsInput { get; set; }

        public FakeTerminal Type(string text)
        {
            foreach (var c in text) _keys.Enqueue(new ConsoleKeyInfo(c, CharKey(c), false, false, false));
            return this;
        }

        public FakeTerminal Press(ConsoleKey key, bool ctrl = false, bool alt = false, char ch = '\0')
        {
            _keys.Enqueue(new ConsoleKeyInfo(ch, key, false, alt, ctrl));
            return this;
        }

        public FakeTerminal Enter() => Press(ConsoleKey.Enter, ch: '\r');

        public ConsoleKeyInfo ReadKey() =>
            _keys.Count > 0 ? _keys.Dequeue() : throw new InvalidOperationException("The test ran out of keys.");

        public void Write(string text, ConsoleColor? color = null)
        {
            Output.Append(text);
            foreach (var c in text)
            {
                if (c == '\n') { CursorLeft = 0; CursorTop++; continue; }
                if (c == '\r') continue;
                if (++CursorLeft >= width) { CursorLeft = 0; CursorTop++; }
            }
        }

        public void SetCursor(int left, int top) => (CursorLeft, CursorTop) = (left, top);

        public void Clear() => (CursorLeft, CursorTop) = (0, 0);

        private static ConsoleKey CharKey(char c) => char.ToUpperInvariant(c) switch
        {
            >= 'A' and <= 'Z' and var u => (ConsoleKey)u,
            >= '0' and <= '9' => (ConsoleKey)('0' + (c - '0')),
            ' ' => ConsoleKey.Spacebar,
            _ => ConsoleKey.Oem1,
        };
    }

    private static LineResult Read(FakeTerminal terminal, History? history = null, Func<string, int, CompletionList?>? complete = null) =>
        new LineEditor(terminal, history ?? History.InMemory(), complete).ReadLine("> ");

    [Fact]
    public void Typing_and_enter_returns_the_line()
    {
        var result = Read(new FakeTerminal().Type("db.Users.Count()").Enter());

        Assert.Equal(new LineResult(LineStatus.Line, "db.Users.Count()"), result);
    }

    [Fact]
    public void Cursor_keys_edit_in_the_middle()
    {
        var terminal = new FakeTerminal()
            .Type("ac").Press(ConsoleKey.LeftArrow).Type("b")       // abc
            .Press(ConsoleKey.Home).Type(">")                       // >abc
            .Press(ConsoleKey.End).Press(ConsoleKey.Backspace)      // >ab
            .Press(ConsoleKey.Home).Press(ConsoleKey.Delete)        // ab
            .Enter();

        Assert.Equal("ab", Read(terminal).Text);
    }

    [Fact]
    public void Emacs_keys_work()
    {
        var terminal = new FakeTerminal()
            .Type("var user = db").Press(ConsoleKey.W, ctrl: true)   // var user =
            .Type("x").Press(ConsoleKey.A, ctrl: true).Press(ConsoleKey.K, ctrl: true)
            .Type("first").Press(ConsoleKey.E, ctrl: true).Type(" last")
            .Press(ConsoleKey.LeftArrow, ctrl: true).Press(ConsoleKey.U, ctrl: true)
            .Enter();

        Assert.Equal("last", Read(terminal).Text);
    }

    [Fact]
    public void Ctrl_c_drops_the_line_and_ctrl_d_on_empty_leaves()
    {
        Assert.Equal(LineStatus.Cancelled, Read(new FakeTerminal().Type("oops").Press(ConsoleKey.C, ctrl: true)).Status);
        Assert.Equal(LineStatus.EndOfInput, Read(new FakeTerminal().Press(ConsoleKey.D, ctrl: true)).Status);
    }

    [Fact]
    public void Ctrl_d_with_text_deletes_instead_of_leaving()
    {
        var terminal = new FakeTerminal().Type("ab").Press(ConsoleKey.Home).Press(ConsoleKey.D, ctrl: true).Enter();

        Assert.Equal("b", Read(terminal).Text);
    }

    [Fact]
    public void Up_and_down_walk_history_and_come_back_to_the_draft()
    {
        var history = History.InMemory("one", "two");
        var terminal = new FakeTerminal()
            .Press(ConsoleKey.UpArrow).Press(ConsoleKey.UpArrow)       // one
            .Press(ConsoleKey.DownArrow)                               // two
            .Press(ConsoleKey.DownArrow)                               // back to the empty draft
            .Type("new").Enter();

        Assert.Equal("new", Read(terminal, history).Text);
        Assert.Equal("one", Read(new FakeTerminal().Press(ConsoleKey.UpArrow).Press(ConsoleKey.UpArrow).Enter(), history).Text);
    }

    [Fact]
    public void Up_searches_history_by_what_was_typed()
    {
        var history = History.InMemory("db.Users.Count()", "var x = 1", "db.Posts.ToList()", "x");

        var first = Read(new FakeTerminal().Type("db.").Press(ConsoleKey.UpArrow).Enter(), history);
        var second = Read(new FakeTerminal().Type("db.").Press(ConsoleKey.UpArrow).Press(ConsoleKey.UpArrow).Enter(), history);

        Assert.Equal("db.Posts.ToList()", first.Text);
        Assert.Equal("db.Users.Count()", second.Text);
    }

    [Fact]
    public void Tab_with_one_candidate_completes_it()
    {
        CompletionList Complete(string line, int caret) => new(3, ["Projects"]);

        var result = Read(new FakeTerminal().Type("db.Pro").Press(ConsoleKey.Tab, ch: '\t').Type(".Count()").Enter(), complete: Complete);

        Assert.Equal("db.Projects.Count()", result.Text);
    }

    [Fact]
    public void Tab_extends_to_the_common_prefix_then_lists_the_choices()
    {
        CompletionList Complete(string line, int caret) => new(3, ["ProjectNotes", "Projects"]);

        var terminal = new FakeTerminal().Type("db.Pro")
            .Press(ConsoleKey.Tab, ch: '\t')   // -> db.Project
            .Press(ConsoleKey.Tab, ch: '\t')   // nothing more in common: list both
            .Type("s").Enter();

        var result = Read(terminal, complete: Complete);

        Assert.Equal("db.Projects", result.Text);
        Assert.Contains("ProjectNotes", terminal.Output.ToString());
    }

    [Fact]
    public void A_failing_completion_never_breaks_typing()
    {
        CompletionList Complete(string line, int caret) => throw new InvalidOperationException("boom");

        var result = Read(new FakeTerminal().Type("db.").Press(ConsoleKey.Tab, ch: '\t').Type("x").Enter(), complete: Complete);

        Assert.Equal("db.x", result.Text);
    }

    [Fact]
    public void Long_lines_that_wrap_are_still_edited_correctly()
    {
        var longText = new string('a', 30);
        var terminal = new FakeTerminal(width: 20)
            .Type(longText).Press(ConsoleKey.Home).Type("b").Press(ConsoleKey.End).Type("c").Enter();

        Assert.Equal("b" + longText + "c", Read(terminal).Text);
    }
}
