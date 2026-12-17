namespace SLSKDONET.Events;

public class SearchRequestedEvent
{
    public string Query { get; }
    public SearchRequestedEvent(string query)
    {
        Query = query;
    }
}

public class SetCamelotKeyFilterEvent
{
    public string? Key { get; }
    public SetCamelotKeyFilterEvent(string? key) => Key = key;
}
