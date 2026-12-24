using Content.Server.Cargo.Systems;
using Content.Shared.Stacks;
using Content.Shared.Whitelist;
using Robust.Shared.Prototypes;

namespace Content.Server.Cargo.Components;

[RegisterComponent]
[Access(typeof(CargoSystem))]
public sealed partial class CargoPalletConsoleComponent : Component
{
    [ViewVariables(VVAccess.ReadWrite), DataField("cashType")]
    public ProtoId<StackPrototype> CashType = "Credit";

    // Frontier
    // LuaM-start
    internal ulong SaleRevision;
    internal EntityUid SaleGrid;
    internal Vector2i SaleTile;
    internal readonly List<EntityUid> SalePads = new();
    // LuaM-end

    // Radius for purchase deliveries only. // LuaM
    // Can be modified individually when mapping, so that consoles have a further reach
    [DataField("palletDistance")]
    public int PalletDistance = 8;

    // The whitelist that determines what goods can be sold.  Accepts everything if null.
    [DataField]
    public EntityWhitelist? Whitelist;
    // End Frontier
}
