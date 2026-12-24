using Content.Shared._Mono.ItemTax.Components;
using Content.Shared._NF.Bank.Components;

namespace Content.Server._LuaM.Contraband;

[RegisterComponent]
public sealed partial class EconomicContrabandComponent : Component
{
    [DataField] public bool Military;
    [DataField(required: true)] public int Percent;
}

[RegisterComponent]
public sealed partial class IllegalResearchComponent : Component
{
    // One server can process a single clandestine batch at a time.
    public EntityUid? Printer;
}

[RegisterComponent]
public sealed partial class ResearchDetectorComponent : Component { }

public sealed class ContrabandSale
{
    private readonly IEntityManager _entities;
    public readonly Action<EntityUid, double> Priced;
    public double Multiplier;
    public double MilitarySales, CivilSales, MilitaryFine, CivilFine;
    public double Total => MilitarySales + CivilSales;

    public ContrabandSale(IEntityManager entities)
    {
        _entities = entities;
        Priced = Add;
    }

    private void Add(EntityUid uid, double price)
    {
        if (price <= 0)
            return;

        var value = price * Multiplier;
        double rate;
        if (_entities.TryGetComponent<EconomicContrabandComponent>(uid, out var item))
        {
            rate = item.Percent / 100d;
            if (!item.Military)
            {
                CivilSales += value;
                CivilFine += value * rate;
                return;
            }
        }
        else if (_entities.TryGetComponent<ItemTaxComponent>(uid, out var tax)
                 && tax.TaxAccounts.TryGetValue(SectorBankAccount.Nfsd, out var coeff) && coeff < 0)
            rate = -coeff;
        else
            return;

        MilitarySales += value;
        MilitaryFine += value * rate;
    }
}
