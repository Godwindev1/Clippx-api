record ClipRequest(string? Url = null, string? SourceId = null, string Start = "", string End = "", bool Vertical = false);
record SuggestRequest(string? Url = null, string? SourceId = null);
record Suggestion(string Start, string End, string Title, string Reason);

class Job
{
    public string Id { get; set; } = "";
    public string Status { get; set; } = "queued"; // queued | running | done | error
    public string? Error { get; set; }
    public ClipRequest Request { get; set; } = null!;
}
