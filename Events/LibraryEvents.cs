namespace SLSKDONET.Events;

public class SetCamelotKeyFilterEvent
{
    public string? Key { get; }
    public SetCamelotKeyFilterEvent(string? key) => Key = key;
}
