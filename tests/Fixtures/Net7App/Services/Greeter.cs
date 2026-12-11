namespace SampleApp.Services;

public interface IGreeter
{
    string Greet(string name);
}

public class Greeter(IConfiguration config) : IGreeter
{
    public string Greet(string name) => $"{config["Greeting"] ?? "Hello"}, {name}!";
}
