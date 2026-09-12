namespace TabloTV.Core;

/// <summary>
/// Port of the Swift app's <c>TabloError</c>: a user-presentable failure. The
/// message is shown verbatim in alerts, so it must read as a sentence.
/// </summary>
public sealed class TabloException : Exception
{
    public TabloException(string message) : base(message)
    {
    }

    public TabloException(string message, Exception inner) : base(message, inner)
    {
    }
}
