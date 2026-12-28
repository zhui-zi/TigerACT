namespace TigerACT.ActRuntime;

public sealed record ActOverlayTemplate(
    string Name,
    string Uri,
    int Width,
    int Height,
    bool IsCactbot = false);
