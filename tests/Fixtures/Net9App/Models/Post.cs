namespace SampleApp.Models;

public class Post
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public bool Published { get; set; }
    public int UserId { get; set; }
    public User? User { get; set; }
}
