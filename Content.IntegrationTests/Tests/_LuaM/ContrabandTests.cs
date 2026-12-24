using System.Numerics;
using Content.Server._NF.Bank;
using Content.Server._NF.SectorServices;
using Content.Shared._NF.Bank.BUI;
using Content.Shared._NF.Bank.Components;
using Content.Server.Lathe;
using Content.Server.Lathe.Components;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Research.Systems;
using Content.Shared.Research.Prototypes;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Content.Server._LuaM.Contraband;
using Content.Server.Cargo.Systems;
using Content.Shared.Emag.Systems;
using Content.Shared.Research.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._LuaM;

[TestFixture]
public sealed class ContrabandTests
{
    [Test]
    public async Task ServerEligibilityAndMixedSale()
    {
        await using var pair = await PoolManager.GetServerClient();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.ResolveDependency<IEntityManager>();
            var pricing = entities.System<PricingSystem>();
            var actor = entities.SpawnEntity("MobHuman", MapCoordinates.Nullspace);
            foreach (var suffix in new[] { "", "Debug", "TSFMC", "Rogues", "Ussp", "MMC", "Merc", "POI", "Colossus" })
            {
                var server = entities.SpawnEntity("ResearchAndDevelopmentServer" + suffix, MapCoordinates.Nullspace);
                var ev = new GotEmaggedEvent(actor, EmagType.Interaction);
                entities.EventBus.RaiseLocalEvent(server, ref ev);
                Assert.That(ev.Handled, Is.EqualTo(suffix == ""), suffix);
                Assert.That(entities.HasComponent<IllegalResearchComponent>(server), Is.EqualTo(suffix == ""), suffix);
                var db = entities.GetComponent<TechnologyDatabaseComponent>(server);
                var disciplines = db.SupportedDisciplines;
                Assert.That(disciplines.Contains("Contraband"), Is.EqualTo(suffix is "" or "Debug"), suffix);
                entities.DeleteEntity(server);
            }

            var sale = new ContrabandSale(entities) { Multiplier = 1 };
            foreach (var id in new[] { "IllegalBatchMirage", "IllegalBatchMatrix", "FentanylSolidified", "SheetSteel1" })
            {
                var item = entities.SpawnEntity(id, MapCoordinates.Nullspace);
                pricing.GetPriceWithVendingDiscount(item, actor, priced: sale.Priced);
                entities.DeleteEntity(item);
            }
            Assert.That(sale.CivilSales, Is.EqualTo(35000));
            Assert.That(sale.CivilFine, Is.EqualTo(8750));
            Assert.That(sale.MilitarySales, Is.GreaterThanOrEqualTo(360000));
            Assert.That(sale.MilitaryFine, Is.EqualTo(175000 + (sale.MilitarySales - 350000) * 0.3).Within(0.01));
            entities.DeleteEntity(actor);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ProductionRequiresTheServerAndSharesItsCapacity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var research = entities.System<ResearchSystem>();
            var lathes = entities.System<LatheSystem>();
            var materials = entities.System<MaterialStorageSystem>();
            var maps = entities.System<SharedMapSystem>();
            EntityUid Spawn(string id, int offset)
            {
                maps.SetTile(map.Grid, new Vector2i(offset, 0), map.Tile.Tile);
                var uid = entities.SpawnEntity(id, map.GridCoords.Offset(new Vector2(offset + 0.5f, 0.5f)));
                entities.RemoveComponent<ApcPowerReceiverComponent>(uid);
                return uid;
            }

            var server = Spawn("ResearchAndDevelopmentServer", 1);
            var first = Spawn("Protolathe", 2);
            var second = Spawn("Protolathe", 3);
            var console = Spawn("ComputerCrimeControl", 4);
            var bank = entities.System<BankSystem>();
            if (!bank.TryGetBalance(SectorBankAccount.Frontier, out _))
                entities.EnsureComponent<StationSectorServiceHostComponent>(console);
            int Balance(SectorBankAccount account)
            {
                Assert.That(bank.TryGetBalance(account, out var value), Is.True);
                return value;
            }

            var civil = SectorBankAccount.Frontier;
            var military = SectorBankAccount.Nfsd;
            bank.TrySectorDeposit(civil, 10000, LedgerEntryType.ColonialOutpostSales);
            var before = Balance(civil);
            var crime = entities.System<CrimeSystem>();
            var mixed = new ContrabandSale(entities)
            {
                CivilSales = 35000, CivilFine = 8750,
                MilitarySales = 400000000, MilitaryFine = int.MaxValue,
            };
            crime.Record(console, mixed);
            Assert.That(Balance(civil), Is.EqualTo(before - 8750));
            Assert.That(Balance(military), Is.Zero);
            crime.Record(console, mixed);
            Assert.That(Balance(military), Is.Zero);
            Spawn("ResearchDetector", 5);
            var id = new ProtoId<LatheRecipePrototype>("IllegalBatchMirage");
            var recipe = pair.Server.ResolveDependency<IPrototypeManager>().Index(id);
            var ev = new GotEmaggedEvent(first, EmagType.Interaction);
            entities.EventBus.RaiseLocalEvent(server, ref ev);
            research.AddTechnology(server, "IllegalResearchRoot");
            research.AddTechnology(server, recipe.ID);
            foreach (var lathe in new[] { first, second })
            {
                research.RegisterClient(lathe, server);
                foreach (var (material, amount) in recipe.Materials)
                    Assert.That(materials.TryChangeMaterialAmount(lathe, material.Id, amount), Is.True);
                Assert.That(lathes.TryAddToQueue(lathe, recipe, 1), Is.True);
            }

            Assert.That(lathes.TryStartProducing(first), Is.True);
            Assert.That(entities.GetComponent<LatheProducingComponent>(first).ProductionLength, Is.EqualTo(recipe.CompleteTime));
            Assert.That(lathes.TryStartProducing(second), Is.False);
            lathes.FinishProducing(first);
            Assert.That(lathes.TryStartProducing(second), Is.True);
        });
        await pair.CleanReturnAsync();
    }
}
