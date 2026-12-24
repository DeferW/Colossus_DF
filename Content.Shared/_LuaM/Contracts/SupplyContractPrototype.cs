/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using Content.Shared.Stacks;
using Content.Shared.Chemistry.Reagent;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._LuaM.Contracts;

[Serializable, NetSerializable]
public enum ContractTier : byte { Small, Medium, Large, Bulk }

[Flags]
public enum SupplyIndustry : byte { None = 0, Mmc = 1, Union = 2, Tsf = 4, Colossus = 8, Pdv = 16 }

[Prototype]
public sealed partial class SupplyContractPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public LocId Name;
    [DataField(required: true)] public string Client = default!;
    [DataField(required: true)] public ContractTier Tier;
    [DataField] public Dictionary<ProtoId<StackPrototype>, int> Goods = new();
    [DataField(required: true)] public int Minutes;
    [DataField(required: true)] public int Premium;
    [DataField] public int Deposit;
    [DataField] public int MinPlayers;
    [DataField] public int Logistics;
    [DataField] public int Research;
    [DataField] public Dictionary<EntProtoId, int> Items = new();
    [DataField] public SupplyIndustry[] Industries = Array.Empty<SupplyIndustry>();
    [DataField] public Dictionary<ProtoId<ReagentPrototype>, int> Medicines = new();
    [DataField(required: true)] public LocId Brief;
    [DataField(required: true)] public int Publication;
    public bool RequiresMmc => Array.IndexOf(Industries, SupplyIndustry.Mmc) >= 0;
    [DataField] public int AnomalyCores;

    public (int Reward, int Bond, int Bonus) Quote(double value, int procurement)
    {
        var basis = checked((int)Math.Ceiling(value));
        var bonus = checked((int)((long)basis * Premium / 100 + Logistics + Research + procurement));
        var reward = checked(basis + bonus);
        return (reward, checked((int)((long)reward * Deposit / 100)), bonus);
    }
}

// Contract-only rates replace the pallet price. Their full cost consumes the premium budget.
[Prototype]
public sealed partial class SupplyRatesPrototype : IPrototype
{
    [IdDataField] public string ID { get; private set; } = default!;
    [DataField(required: true)] public Dictionary<ProtoId<StackPrototype>, int> Goods = new();
    [DataField(required: true)] public Dictionary<EntProtoId, int> Items = new();
    [DataField(required: true)] public int AnomalyCore;
    [DataField(required: true)] public Dictionary<ProtoId<ReagentPrototype>, int> Medicines = new();
}

[Serializable, NetSerializable]
public enum ContractAction : byte { Browse, Reserve, Deliver, Cancel }

[Serializable, NetSerializable]
public sealed class ContractRequest(ContractAction action, int id = 0) : BoundUserInterfaceMessage
{
    public readonly ContractAction Action = action;
    public readonly int Id = id;
}

[Serializable, NetSerializable]
public sealed class ContractLine(string name, int have, int need, string icon, bool gun = false)
{
    public readonly string Name = name;
    public readonly string Icon = icon;
    public readonly bool Gun = gun;
    public readonly int Have = have;
    public readonly int Need = need;
}

[Serializable, NetSerializable]
public sealed class ContractCard(int id, string title, ContractTier tier, List<ContractLine> lines,
    bool mine, int reward, int bond, int seconds, int duration, string client, string brief = "")
{
    public readonly int Id = id;
    public readonly string Client = client;
    public readonly string Brief = brief;
    public readonly string Title = title;
    public readonly ContractTier Tier = tier;
    public readonly List<ContractLine> Lines = lines;
    public readonly bool Mine = mine;
    public readonly int Reward = reward;
    public readonly int Bond = bond;
    public readonly int Seconds = seconds;
    public readonly int Duration = duration;
    public bool Open => Bond == 0;
    public bool Ready => Lines.TrueForAll(line => line.Have >= line.Need);
}

[Serializable, NetSerializable]
public sealed class ContractBoard(List<ContractCard> cards, string status) : BoundUserInterfaceMessage
{
    public readonly List<ContractCard> Cards = cards;
    public readonly string Status = status;
}
