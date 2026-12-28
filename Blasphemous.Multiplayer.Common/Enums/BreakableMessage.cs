namespace Blasphemous.Multiplayer.Common.Enums;

public enum BreakableMessage : byte
{
    Request,
    Commit,
    Cancel,
    Granted,
    Broken,
    Busy,
    RoomReady,
    Reset,
    Reward,
    CommitWithOrientation,
    BrokenWithOrientation,
}
