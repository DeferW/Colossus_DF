/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client.Cargo.UI;
using Content.Client.Guidebook;
using Content.Client.Guidebook.Controls;
using Content.Client.Guidebook.Richtext;
using Content.Client.UserInterface.Systems.Guidebook;
using Content.Shared.Guidebook;
using Content.Shared.Verbs;
using Robust.Shared.ContentPack;
using Robust.Shared.Localization;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;
using Robust.Shared.Map;
using Content.Server.Cargo.Components;
using Content.Server._LuaM.Contracts;
using Content.Server._NF.Bank;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Cargo;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Events;
using Robust.Server.Player;
using Content.Server.Cargo.Systems;
using Content.Shared._LuaM.Contracts;
using Content.Shared.Stacks;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._LuaM;

[TestFixture]
public sealed class SupplyContractTest
{
    [Test]
    public async Task IncompleteAndDuplicateDeliveriesDoNotConsumeCargo()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            DummyTicker = false,
            Connected = true,
            Dirty = true,
        });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var actor = server.ResolveDependency<IPlayerManager>().Sessions.Single().AttachedEntity!.Value;
            var maps = entities.System<SharedMapSystem>();
            var origin = maps.TileIndicesFor(map.Grid.Owner, map.Grid.Comp, map.GridCoords);
            maps.SetTile(map.Grid, origin + new Vector2i(-1, 0), map.Tile.Tile);
            var console = entities.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords.Offset(new Vector2(-1, 0)));
            entities.SpawnEntity("CargoPalletSell", map.GridCoords);
            var bank = entities.System<BankSystem>();
            entities.EnsureComponent<BankAccountComponent>(actor);
            Assert.That(bank.TryBankDeposit(actor, 100000, false), Is.True);
            int Balance()
            {
                Assert.That(bank.TryGetBalance(actor, out var balance), Is.True);
                return balance;
            }
            void Act(ContractAction action, int id) => entities.EventBus.RaiseLocalEvent(console,
                new ContractRequest(action, id) { Actor = actor, UiKey = CargoPalletConsoleUiKey.Sale });

            var stacks = entities.System<Content.Server.Stack.StackSystem>();
            var items = new List<EntityUid>();
            void Add(string prototype, int count)
            {
                var item = entities.SpawnEntity(prototype, map.GridCoords);
                stacks.SetCount(item, count);
                items.Add(item);
            }

            int Total() => items.Where(entities.EntityExists).Sum(e => entities.GetComponent<StackComponent>(e).Count);
            void Deliver() => entities.EventBus.RaiseLocalEvent(console,
                new ContractRequest(ContractAction.Deliver, 1) { Actor = actor, UiKey = CargoPalletConsoleUiKey.Sale });

            Add("SheetSteel1", 25);
            Deliver();
            Assert.That(Total(), Is.EqualTo(25));

            // New low-pop boards generate small and medium first, then one more of each.
            var start = Balance();
            Act(ContractAction.Reserve, 2);
            var held = Balance();
            Assert.That(held, Is.LessThan(start));
            Act(ContractAction.Reserve, 2);
            Act(ContractAction.Deliver, 2);
            Assert.That(Balance(), Is.EqualTo(held));
            Act(ContractAction.Cancel, 2);
            Act(ContractAction.Cancel, 2);
            Assert.That(Balance(), Is.EqualTo(held));

            // Supply every possible open order with an extra unit of every stack.
            var prototypes = server.ResolveDependency<IPrototypeManager>();
            void Supply(SupplyContractPrototype template)
            {
                for (var i = 0; i < template.AnomalyCores; i++)
                    entities.SpawnEntity("AnomalyCoreGravityInert", map.GridCoords);
                foreach (var (type, count) in template.Medicines)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var jug = entities.SpawnEntity("Jug", map.GridCoords);
                        var solutions = entities.System<Content.Shared.Chemistry.EntitySystems.SharedSolutionContainerSystem>();
                        Assert.That(solutions.TryGetSolution(jug, "beaker", out _, out var liquid), Is.True);
                        liquid!.AddReagent(type.ToString(), 200);
                    }
                }
                foreach (var (type, need) in template.Goods)
                {
                    var proto = prototypes.Index(type);
                    var limit = proto.MaxCount ?? (need + 1);
                    for (var n = need + 1; n > 0; n -= limit)
                        Add(proto.Spawn.ToString(), System.Math.Min(n, limit));
                }
                foreach (var (type, count) in template.Items)
                {
                    for (var i = 0; i < count; i++)
                        entities.SpawnEntity(type, map.GridCoords);
                }
            }
            var small = prototypes.EnumeratePrototypes<SupplyContractPrototype>()
                .Where(t => t.Tier == ContractTier.Small).ToList();
            foreach (var template in small)
                Supply(template);
            int Cash() => entities.EntityQuery<StackComponent>().Where(c => c.StackTypeId == "Credit").Sum(c => c.Count);
            var cashBefore = Cash();
            var before = Total();
            Deliver();
            var left = Total();
            var cashAfter = Cash();
            Assert.That(cashAfter, Is.GreaterThan(cashBefore));
            Assert.That(small.Select(template => template.Goods.Values.Sum()), Does.Contain(before - left));
            Deliver();
            Assert.That(Total(), Is.EqualTo(left));
            Assert.That(Cash(), Is.EqualTo(cashAfter));

            // Find the other medium regardless of the order in which spare slots were filled.
            foreach (var id in new[] { 3, 4 })
                Act(ContractAction.Reserve, id);
            Assert.That(Balance(), Is.LessThan(held));
            foreach (var template in prototypes.EnumeratePrototypes<SupplyContractPrototype>()
                         .Where(t => t.Tier == ContractTier.Medium && t.Industries.Length == 0))
                Supply(template);
            foreach (var id in new[] { 3, 4 })
            {
                Act(ContractAction.Deliver, id);
                Act(ContractAction.Deliver, id);
            }
            Assert.That(Balance(), Is.EqualTo(held));

            // The new medium slots must both refund when the round ends early.
            for (var id = 5; id <= 10; id++)
                Act(ContractAction.Reserve, id);
            Assert.That(Balance(), Is.LessThan(held));
            var contracts = entities.System<SupplyContractSystem>();
            contracts.SetPopulationOverride(true);
            Act(ContractAction.Browse, 0);
            contracts.SetPopulationOverride(false);
            Assert.That(Balance(), Is.LessThan(held));
            entities.System<Content.Server.GameTicking.GameTicker>().EndRound();
            Assert.That(Balance(), Is.EqualTo(held));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SaleConsoleExamineHelpOpensSupplyContracts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client;
            var prototypes = client.ResolveDependency<IPrototypeManager>();
            var entities = client.EntMan;
            var guides = entities.System<GuidebookSystem>();
            var ui = client.ResolveDependency<IUserInterfaceManager>().GetUIController<GuidebookUIController>();
            const string guide = "LuaMSupplyContracts";
            ProtoId<GuideEntryPrototype> activities = "ColossusActivities";
            Assert.That(prototypes.Index(activities).Children.Select(c => c.ToString()),
                Does.Contain(guide));
            using var reader = client.ResolveDependency<IResourceManager>()
                .ContentFileReadText(prototypes.Index<GuideEntryPrototype>(guide).Text);
            using var document = new Document();
            Assert.That(client.ResolveDependency<DocumentParsingManager>().TryAddMarkup(document, reader.ReadToEnd()), Is.True);

            foreach (var id in new[] { "ComputerPalletConsole", "ComputerPalletConsoleNFHighMarket",
                         "ComputerTabletopPalletConsoleNFNormalMarket", "LuaMComputerPalletConsoleStationMarket",
                         "LuaMComputerTabletopPalletConsoleStationMarket" })
            {
                var uid = entities.SpawnEntity(id, MapCoordinates.Nullspace);
                ProtoId<GuideEntryPrototype>? opened = null;
                void Capture(List<ProtoId<GuideEntryPrototype>> entries, List<ProtoId<GuideEntryPrototype>> roots,
                    ProtoId<GuideEntryPrototype>? selected, bool children, ProtoId<GuideEntryPrototype>? start)
                    => opened = start;
                guides.OnGuidebookOpen += Capture;
                try
                {
                    var verbs = entities.System<SharedVerbSystem>().GetLocalVerbs(uid, uid, typeof(ExamineVerb), true);
                    verbs.Single(v => v.Text == Loc.GetString("guide-help-verb")).Act();
                    Assert.That(opened?.ToString(), Is.EqualTo(guide), id);
                }
                finally
                {
                    guides.OnGuidebookOpen -= Capture;
                    ui.CloseGuidebook();
                    entities.DeleteEntity(uid);
                }
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ContractMenuShowsProgressAndGatesDelivery()
    {
        await using var pair = await PoolManager.GetServerClient();
        await pair.Client.WaitAssertion(() =>
        {
            using var window = new CargoPalletMenu();
            window.SetupContracts();
            window.SetSize = new Vector2(820, 600);
            window.Open();
            window.Browse(false);
            var cards = window.FindControl<BoxContainer>("Cards");
            foreach (var have in new[] { 1, 2 })
            {
                var lines = new List<ContractLine> { new("Sample", have, 2, "SheetSteel1") };
                var card = new ContractCard(1, "Supply", ContractTier.Bulk, lines, true, 1400000, 350000, 3600, 60, "Meow", "A field report from the customer.");
                var open = new ContractCard(2, "Open", ContractTier.Small, lines, false, 40000, 0, 900, 15, "DrakeIndustries");
                var board = new ContractBoard(new List<ContractCard> { card, open }, "OK");
                window.Browse(false);
                window.ShowBoard(board);
                Assert.That(cards.Children.Single().Children.Single().Children.OfType<Button>().Count(), Is.EqualTo(1));
                window.Browse(true);
                window.ShowBoard(board);
                Assert.That(window.FindControl<Label>("MineHelp").Visible, Is.True);
                var size = new Vector2(820, 600);
                window.Measure(size);
                window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                // Refresh invalidates the list, not the outer window. Process the queued
                // layout pass using the bounds originally allocated by the scroll container.
                if (!cards.IsArrangeValid)
                    cards.Arrange(UIBox2.FromDimensions(cards.Position, cards.Size));
                var panel = cards.Children.Single();
                var box = panel.Children.Single();
                var deliver = box.Children.OfType<Button>().First();
                Assert.That(deliver.Disabled, Is.EqualTo(have < 2));
                Assert.That(deliver.Width, Is.GreaterThan(0),
                    $"have={have}, window={window.Size}, cards={cards.Size}, panel={panel.Size}, box={box.Size}");
            }
            window.Close();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SalePalletsFollowConnectedTiles()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var cargo = entities.System<CargoSystem>();
            EntityUid Spawn(string id, int x, int y = 0)
            {
                maps.SetTile(map.Grid, new Vector2i(x, y), map.Tile.Tile);
                return entities.SpawnEntity(id, map.GridCoords.Offset(new Vector2(x + 0.5f, y + 0.5f)));
            }

            var console = Spawn("ComputerPalletConsoleNFNormalMarket", 0);
            var component = entities.GetComponent<CargoPalletConsoleComponent>(console);
            var goods = new List<EntityUid>();
            void Check(params EntityUid[] expected)
            {
                goods.Clear();
                Assert.That(cargo.GetContractCargo((console, component), goods), Is.EqualTo(expected.Length > 0));
                Assert.That(goods, Is.EquivalentTo(expected));
                entities.EventBus.RaiseLocalEvent(console, new CargoPalletAppraiseMessage());
                Assert.That(entities.System<SharedUserInterfaceSystem>().TryGetUiState<CargoPalletConsoleInterfaceState>(
                    console, CargoPalletConsoleUiKey.Sale, out var state), Is.True);
                Assert.That(state!.Count, Is.EqualTo(expected.Length));
            }

            // Outside the square, even though closer than its corner.
            Spawn("CargoPalletSell", -6);
            Spawn("SheetSteel1", -6);
            Check();
            var root = Spawn("CargoPalletSell", 5, 5);
            var edge = Spawn("SheetSteel1", 5, 5);
            Check(edge);
            Spawn("CargoPalletSell", -5, -5);
            var other = Spawn("SheetSteel1", -5, -5);
            Check(edge, other);
            entities.DeleteEntity(root);
            Check(other);

            Spawn("CargoPalletSell", -1);
            var left = Spawn("SheetSteel1", -1);
            Spawn("CargoPalletSell", 1, 1);
            var corner = Spawn("SheetSteel1", 1, 1);
            var bridge = Spawn("CargoPalletBuy", 1);
            for (var x = 2; x <= 12; x++)
                Spawn("CargoPalletSell", x);
            var far = Spawn("SheetSteel1", 12);
            Check(left);
            entities.DeleteEntity(bridge);
            Check(left);
            bridge = Spawn("CargoPalletSell", 1);
            Check(left, corner, far);
            var transforms = entities.System<SharedTransformSystem>();
            transforms.Unanchor(bridge);
            Check(left);
            Assert.That(transforms.AnchorEntity(bridge), Is.True);
            Check(left, corner, far);
            entities.DeleteEntity(bridge);
            Check(left);
            Spawn("CargoPalletSell", 0, 1);
            Spawn("CargoPalletSell", 2, 1);
            Spawn("CargoPalletSell", 3, 1);
            Check(left, corner, far);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LargeDeliveryUsesFreshStock()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var origin = maps.TileIndicesFor(map.Grid.Owner, map.Grid.Comp, map.GridCoords);
            maps.SetTile(map.Grid, origin + new Vector2i(-1, 0), map.Tile.Tile);
            var console = entities.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords.Offset(new Vector2(-1, 0)));
            var component = entities.GetComponent<CargoPalletConsoleComponent>(console);
            entities.SpawnEntity("CargoPalletSell", map.GridCoords);
            var cargo = entities.System<CargoSystem>();
            var contracts = entities.System<SupplyContractSystem>();
            var goods = new List<EntityUid>();
            var batch = new List<EntityUid>();
            for (var i = 0; i < 500; i++)
                batch.Add(entities.SpawnEntity("SheetSteel1", map.GridCoords));

            int Snapshot()
            {
                goods.Clear();
                if (!cargo.GetContractCargo((console, component), goods))
                    return -1;
                return contracts.IndexCargo(goods, out _).GetValueOrDefault("stack/Steel")?.Count ?? 0;
            }

            Assert.That(Snapshot(), Is.EqualTo(500));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
                Assert.That(Snapshot(), Is.EqualTo(500));
            timer.Stop();
            TestContext.Progress.WriteLine($"500 stacks, 20 scans with indexing: {timer.Elapsed.TotalMilliseconds:F2} ms");
            entities.DeleteEntity(batch[0]);
            Assert.That(Snapshot(), Is.EqualTo(499));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task IsolatedUraniumStacks()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var radiation = entities.System<Content.Server.Radiation.Systems.RadiationSystem>();
            var stacks = entities.System<Content.Server.Stack.StackSystem>();
            var depleted = entities.SpawnEntity("SheetUraniumDepleted", map.GridCoords);
            Assert.That(entities.HasComponent<Content.Server._Mono.Radiation.ChainRadiationComponent>(depleted), Is.False);
            entities.DeleteEntity(depleted);
            foreach (var count in new[] { 2, 3, 5 })
            {
                var item = entities.SpawnEntity("SheetUraniumFissile1", map.GridCoords);
                stacks.SetCount(item, count);
                Assert.That(stacks.GetCount(item), Is.EqualTo(count));
                var source = entities.GetComponent<Content.Shared.Radiation.Components.RadiationSourceComponent>(item);
                var chain = entities.GetComponent<Content.Server._Mono.Radiation.ChainRadiationComponent>(item);
                for (var i = 0; i < 100; i++)
                {
                    radiation.Update(radiation.GridcastUpdateRate);
                    Assert.That(source.Intensity, Is.LessThan(chain.ExplosionThreshold));
                }
                Assert.That(source.Intensity, Is.GreaterThan(chain.BaseIntensity));
                TestContext.Progress.WriteLine($"Isolated stack {count}: {source.Intensity:F3} / {chain.ExplosionThreshold}");
                entities.DeleteEntity(item);
            }
        });
        await pair.CleanReturnAsync();
    }

    private static string Source(string id) => id switch
    {
        "SpaceCarpTooth" or "SharkMinnowTooth" or "GoliathHide" => "hunt",
        "ArtifactFragment" => "archaeology",
        "ClothingBackpackDroneLootT22" => "drone",
        _ when id.StartsWith("LuaMProduce") => "botany",
        _ when id.StartsWith("MonolithicCrystal") => "monolith",
        _ when id.StartsWith("Scrap") => "salvage",
        _ when id.Contains("Economy") || id.StartsWith("Autosurgeon") && !id.Contains("TSF") => "mmc",
        _ when id.Contains("TSF") || id.StartsWith("ThermalCybernetic") => "tsf",
        "WeaponDP29" or "WeaponRifleAK12" or "WeaponSubMachineGunKedr" or "ClothingOuterHardsuitViperGroupShield" => "union",
        "ClothingOuterHardsuitM93" or "ClothingHeadHardsuitM92x" => "colossus",
        _ when id.Contains("ReactorFuelRod") => "reactor",
        _ when id.Contains("Cybernetic") => "organs",
        _ when id.StartsWith("Clothing") || id.StartsWith("MediumMech") || id.StartsWith("Ullman") ||
            id is "AdvMopItem" or "LauncherSyringe" or "AiCoreElectronics" => "fab",
        "Asm220TorpedoLOSAT" or "SandboxHEMissile" or "CharonSubnuclearSlugAmmo" or "LightFighterOrdinanceQuasarItem" => "ordnance",
        _ when id.StartsWith("ArmorPlate") => "armor",
        _ when id.StartsWith("Weapon") => "weapons",
        _ => "materials",
    };

    [Test]
    public async Task ContractPricesMatchLooseMaterials()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var origin = maps.TileIndicesFor(map.Grid.Owner, map.Grid.Comp, map.GridCoords);
            maps.SetTile(map.Grid, origin + new Vector2i(-1, 0), map.Tile.Tile);
            var console = entities.SpawnEntity("ComputerPalletConsoleNFNormalMarket", map.GridCoords.Offset(new Vector2(-1, 0)));
            var component = entities.GetComponent<CargoPalletConsoleComponent>(console);
            var pad = entities.SpawnEntity("CargoPalletSell", map.GridCoords);
            var cargo = entities.System<CargoSystem>();
            var pricing = entities.System<PricingSystem>();
            var prototypes = server.ResolveDependency<IPrototypeManager>();
            var contracts = entities.System<SupplyContractSystem>();
            var rates = prototypes.EnumeratePrototypes<SupplyRatesPrototype>().Single();
            var grid = entities.GetComponent<TransformComponent>(console).GridUid!.Value;
            var checkedGoods = new HashSet<string>();
            double Audit(EntityUid item, string id, int rate)
            {
                var price = pricing.GetPriceWithVendingDiscount(item, grid);
                Assert.That(double.IsFinite(price) && price >= 0, Is.True, id);
                if (checkedGoods.Add(id))
                    TestContext.Progress.WriteLine($"PALLET {id} {price:F2} {rate}");
                return price;
            }

            var templates = prototypes.EnumeratePrototypes<SupplyContractPrototype>().ToList();
            Assert.That(templates, Has.Count.EqualTo(80));
            Assert.That(templates.Select(t => t.Client).Distinct().Count(), Is.EqualTo(10));
            Assert.That(templates.Select(t => t.Tier).Distinct().Count(), Is.EqualTo(4));
            var cores = prototypes.EnumeratePrototypes<EntityPrototype>()
                .Where(p => !p.Abstract && p.Components.ContainsKey("AnomalyCore"))
                .Select(p => p.ID).ToArray();
            Assert.That(cores, Does.Contain("AnomalyCoreGravity").And.Contain("AnomalyCoreBluespaceInert"));
            Assert.That(rates.Goods["Bluespace"], Is.EqualTo(2250));
            Assert.That(rates.Goods["ArtifactFragment"], Is.EqualTo(400));
            Assert.That(templates.Count(t => t.Medicines.Count > 0), Is.EqualTo(6));
            Assert.That(templates.Count(t => t.Tier == ContractTier.Small), Is.EqualTo(18));
            Assert.That(templates.Count(t => t.Tier == ContractTier.Medium), Is.EqualTo(24));
            Assert.That(templates.Count(t => t.Tier == ContractTier.Large), Is.EqualTo(24));
            Assert.That(templates.Count(t => t.Tier == ContractTier.Bulk), Is.EqualTo(14));
            var refused = new HashSet<string>();
            foreach (var template in templates)
            {
                Assert.That(template.Goods.Keys.Any(k => k.ToString().EndsWith("Ore")), Is.False);
                Assert.That(template.AnomalyCores, Is.InRange(0, 5));
                var sources = template.Goods.Keys.Select(id => Source(id.ToString()))
                    .Concat(template.Items.Keys.Select(id => Source(id.ToString()))).ToHashSet();
                if (template.Medicines.Count > 0)
                    sources.Add("chemistry");
                if (template.AnomalyCores > 0)
                    sources.Add("anomaly");
                Assert.That(sources.Count, Is.GreaterThanOrEqualTo(template.Tier >= ContractTier.Large ? 3 : 2), template.ID);
                Assert.That(template.RequiresMmc, Is.EqualTo(sources.Contains("mmc")), template.ID);
                var tier = (int)template.Tier;
                Assert.That(template.Publication, Is.EqualTo(new[] { 15, 15, 20, 25 }[tier]));
                Assert.That(template.Minutes, Is.EqualTo(new[] { 15, 25, 40, 60 }[tier]));
                Assert.That(template.Deposit, Is.EqualTo(new[] { 0, 10, 15, 20 }[tier]));
                if (template.Items.TryGetValue("ClothingBackpackDroneLootT22", out var boxes))
                    Assert.That(boxes, Is.InRange(3, 6));
                if (template.Goods.TryGetValue("UraniumFissile", out var enriched))
                    Assert.That(enriched, Is.EqualTo(1));
                double value = 0;
                foreach (var (type, count) in template.Goods)
                {
                    Assert.That(count, Is.Positive);
                    var spawn = prototypes.Index(type).Spawn;
                    var item = entities.SpawnEntity(type.ToString() == "Bluespace" ? "MaterialBluespace1" : spawn.ToString(), map.GridCoords);
                    var goods = new List<EntityUid>();
                    Assert.That(cargo.GetContractCargo((console, component), goods), Is.True);
                    Assert.That(goods, Does.Contain(item), spawn.ToString());
                    var stack = entities.GetComponent<StackComponent>(item);
                    Assert.That(stack.Count, Is.EqualTo(1), template.ID);
                    Assert.That(stack.StackTypeId, Is.EqualTo(type));
                    var price = Audit(item, type.ToString(), rates.Goods.GetValueOrDefault(type));
                    if (!rates.Goods.ContainsKey(type))
                    {
                        Assert.That(price, Is.Positive, template.ID);
                        Assert.That(pricing.GetEstimatedPrice(prototypes.Index(spawn)), Is.EqualTo(price).Within(0.001));
                        value += price * count;
                    }
                    entities.DeleteEntity(item);
                }
                foreach (var (type, count) in template.Items)
                {
                    var item = entities.SpawnEntity(type, map.GridCoords);
                    var goods = new List<EntityUid>();
                    Assert.That(cargo.GetContractCargo((console, component), goods,
                        new HashSet<string> { type.ToString() }), Is.True);
                    if (!goods.Contains(item))
                    {
                        var children = entities.GetComponent<TransformComponent>(item).ChildEnumerator;
                        var reason = type.ToString();
                        while (children.MoveNext(out var child))
                            reason += " child=" + entities.GetComponent<MetaDataComponent>(child).EntityPrototype?.ID;
                        if (entities.TryGetComponent<Content.Shared._Mono.ItemTax.Components.ItemTaxComponent>(item, out var tax))
                            reason += " tax=" + string.Join(",", tax.TaxAccounts);
                        refused.Add(reason);
                    }
                    Assert.That(entities.HasComponent<StackComponent>(item), Is.False);
                    var sale = Audit(item, type.ToString(), rates.Items.GetValueOrDefault(type));
                    if (type.ToString() == "ClothingBackpackDroneLootT22")
                    {
                        Assert.That(sale, Is.Positive);
                        Assert.That(rates.Items[type], Is.EqualTo(105000));
                    }
                    if (!rates.Items.ContainsKey(type))
                        value += pricing.GetEstimatedPrice(prototypes.Index(type)) * count;
                    entities.DeleteEntity(item);
                }
                if (template.AnomalyCores > 0)
                {
                    foreach (var id in cores.Where(id => !checkedGoods.Contains(id)))
                    {
                        var item = entities.SpawnEntity(id, map.GridCoords);
                        var goods = new List<EntityUid>();
                        Assert.That(cargo.GetContractCargo((console, component), goods), Is.True);
                        Assert.That(goods, Does.Contain(item), id);
                        var corePrice = Audit(item, id, rates.AnomalyCore);
                        if (id.EndsWith("Inert", System.StringComparison.Ordinal))
                            Assert.That(corePrice, Is.EqualTo(200), id);
                        entities.DeleteEntity(item);
                    }
                }
                var special = template.Goods.Sum(g => rates.Goods.GetValueOrDefault(g.Key) * g.Value)
                    + template.Items.Sum(g => rates.Items.GetValueOrDefault(g.Key) * g.Value)
                    + template.Medicines.Sum(g => rates.Medicines[g.Key] * g.Value)
                    + template.AnomalyCores * rates.AnomalyCore + template.Research;
                var (reward, bond, bonus) = contracts.Quote(template);
                var basis = (int)System.Math.Ceiling(value);
                Assert.That(reward, Is.EqualTo(basis + basis * template.Premium / 100 + template.Logistics + special));
                Assert.That(bonus, Is.EqualTo(reward - basis));
                Assert.That(reward, Is.GreaterThan(value));
                Assert.That(reward, Is.InRange(new[] { 25000, 75000, 250000, 650000 }[tier],
                    new[] { 60000, 200000, 600000, 1500000 }[tier]), template.ID);
                Assert.That(template.Research * 20, Is.LessThanOrEqualTo(reward - template.Research));
                Assert.That(bonus, Is.InRange(1, SupplyContractSystem.Ceiling));
                Assert.That(bond == 0, Is.EqualTo(template.Tier == ContractTier.Small));
                Assert.That(bond, Is.LessThan(reward));
                Assert.That(bond, Is.EqualTo(reward * template.Deposit / 100));
                TestContext.Progress.WriteLine($"{template.ID} base={value} bonus={bonus} reward={reward} bond={bond}");
            }
            var solutions = entities.System<Content.Shared.Chemistry.EntitySystems.SharedSolutionContainerSystem>();
            var samples = new List<EntityUid>();
            foreach (var (id, dose, water) in new[]
                     {
                         ("Jug", 200, 0), ("Jug", 100, 0), ("Jug", 100, 0), ("Jug", 199, 1),
                         ("JugOmnizine", 0, 0), ("JugBicaridine", 0, 0),
                     })
            {
                var jug = entities.SpawnEntity(id, map.GridCoords);
                Assert.That(solutions.TryGetSolution(jug, "beaker", out _, out var liquid), Is.True);
                if (dose > 0)
                    liquid!.AddReagent("Bicaridine", dose);
                if (water > 0)
                    liquid!.AddReagent("Water", water);
                if (id == "JugOmnizine")
                    Audit(jug, "JugOmnizine", rates.Medicines["Omnizine"]);
                samples.Add(jug);
            }
            var jugs = new List<EntityUid>();
            cargo.GetContractCargo((console, component), jugs, new HashSet<string> { "Jug" });
            Assert.That(jugs, Is.EquivalentTo(samples));
            var stock = contracts.IndexCargo(jugs, out var hint);
            Assert.That(hint, Is.Not.Null);
            Assert.That(stock["jug/Bicaridine"].Count, Is.EqualTo(2));
            Assert.That(stock["jug/Omnizine"].Count, Is.EqualTo(1));
            foreach (var sample in samples)
                entities.DeleteEntity(sample);

            foreach (var id in rates.Items.Keys.Where(k => k.ToString().EndsWith("ReactorFuelRod")))
            {
                var item = entities.SpawnEntity(id, map.GridCoords);
                var rod = entities.GetComponent<Content.Shared._FarHorizons.Power.Generation.FissionGenerator.ReactorPartComponent>(item);
                var batch = new List<EntityUid> { item };
                Assert.That(contracts.IndexCargo(batch, out _).ContainsKey(id.ToString()), Is.True);
                rod.Properties ??= new Content.Shared._FarHorizons.Materials.MaterialProperties(prototypes.Index(rod.Material).Properties);
                rod.Properties.FissileIsotopes += 0.01f;
                Assert.That(contracts.IndexCargo(batch, out _), Is.Empty);
                entities.DeleteEntity(item);
            }
            Assert.That(refused, Is.Empty, string.Join("\n", refused));
            entities.DeleteEntity(console);
            entities.DeleteEntity(pad);
        });
        await pair.CleanReturnAsync();
    }
}
