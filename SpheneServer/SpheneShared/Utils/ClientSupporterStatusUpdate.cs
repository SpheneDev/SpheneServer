namespace SpheneShared.Utils;

/// <summary>Internal request used to push a changed supporter flag to connected clients.</summary>
public sealed record ClientSupporterStatusUpdate(string UID);
