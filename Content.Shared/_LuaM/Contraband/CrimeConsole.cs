using Robust.Shared.Serialization;

namespace Content.Shared._LuaM.Contraband;

[RegisterComponent]
public sealed partial class CrimeConsoleComponent : Component { }

[Serializable, NetSerializable]
public enum CrimeUiKey : byte { Key }

[Serializable, NetSerializable]
public sealed class DeclareRogerWar : BoundUserInterfaceMessage { }

[Serializable, NetSerializable]
public sealed class CrimeState(int percent, long turnover, long civil, long military,
    int sales, string history, bool declared, int minutes) : BoundUserInterfaceState
{
    public readonly int Percent = percent;
    public readonly long Turnover = turnover;
    public readonly long Civil = civil;
    public readonly long Military = military;
    public readonly int Sales = sales;
    public readonly string History = history;
    public readonly bool Declared = declared;
    public readonly int Minutes = minutes;
}
