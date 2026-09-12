namespace TabloTV.App;

/// <summary>What the player window should tune to.</summary>
public sealed record WatchTarget(string Path, string Title, int ResumePosition = 0, bool IsLive = false);
