/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client._LuaM.Trade;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Content.Shared.VendingMachines;
using Content.Shared._Crescent.Dispenser;
using Content.Server._LuaM.Trade;
using Content.Server._LuaM.Yupi;
using Content.Server._NF.Bank;
using Content.Server.Cargo.Systems;
using Content.Server.Chat.Systems;
using Content.Shared._LuaM.Trade;
using Content.Shared._LuaM.Yupi;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.Radio;
using Content.Shared.Radio.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._LuaM;

[TestFixture]
public sealed class TradeBoardTest
{
    [Test]
    public async Task BoardTransferAndRadio()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Connected = true, DummyTicker = false, Dirty = true,
        });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var second = await server.AddDummySession();
        await pair.RunTicksSync(30);
        var entities = server.EntMan;
        var seller = default(EntityUid);
        var buyer = default(EntityUid);
        var id = 0;
        var offer = new TradeOffer(TradeCategory.Sell, "Glass", "Sealed", "Depot", "Trade", 10, 1000);
        TradeState Request(EntityUid user, TradeRequest request) =>
            entities.System<TradeBoardSystem>().Process(user, request,
                (sender, code, amount) => entities.System<YupiSystem>().TryTransfer(sender, code, amount, out _, out _, out _));
        int Balance(EntityUid user)
        {
            Assert.That(entities.System<BankSystem>().TryGetBalance(user, out var balance), Is.True);
            return balance;
        }
        await server.WaitAssertion(() =>
        {
            seller = pair.Player!.AttachedEntity!.Value;
            buyer = entities.SpawnEntity(null, map.GridCoords);
            server.PlayerMan.SetAttachedEntity(second, buyer);
            entities.EnsureComponent<BankAccountComponent>(seller);
            entities.EnsureComponent<BankAccountComponent>(buyer);
            var key = entities.SpawnEntity("EncryptionKeyCommon", map.GridCoords);
            var channels = entities.GetComponent<EncryptionKeyComponent>(key).Channels;
            Assert.That(channels.Any(c => c.ToString() == "Common"), Is.True);
            Assert.That(entities.System<ChatSystem>().TryProccessRadioMessage(seller, ":е trade", out _, out var channel), Is.True);
            Assert.That(channel?.ID, Is.EqualTo("LuaMTrade"));
            Assert.That(channel!.MaxRange, Is.Null);
            Assert.That(channels.Any(c => c.ToString() == channel!.ID), Is.True);
            var board = Request(seller, new TradeRequest(TradeAction.Save, offer: offer));
            Assert.That(board.Rejected, Is.False, board.Status);
            id = board.Posts.Single().Id;
            Assert.That(Request(buyer, new TradeRequest(TradeAction.Close, id)).Rejected, Is.True);
            Assert.That(Request(seller, new TradeRequest(TradeAction.Pay, id, amount: 10000, fee: 100)).Rejected, Is.True);
        });
        await pair.RunTicksSync(360);
        await server.WaitAssertion(() =>
        {
            Assert.That(entities.System<BankSystem>().TryBankDeposit(buyer, 20000, false), Is.True);
            var before = Balance(buyer);
            var sellerBefore = Balance(seller);
            var update = Request(seller, new TradeRequest(TradeAction.Save, id, offer));
            Assert.That(update.Rejected, Is.False, update.Status);
            Assert.That(Request(buyer, new TradeRequest(TradeAction.Pay, id, amount: 10000, fee: 100)).Rejected, Is.True);
            id = update.Posts.Single().Id;
            Assert.That(Request(buyer, new TradeRequest(TradeAction.Pay, id, amount: 10000, fee: 99)).Rejected, Is.True);
            Assert.That(Balance(buyer), Is.EqualTo(before));
            var bankSystem = entities.System<YupiSystem>();
            Assert.That(bankSystem.TryTransfer(buyer, update.Code, before, out _, out _, out _),
                Is.EqualTo(YupiTransferResult.InsufficientFunds));
            Assert.That(bankSystem.History(buyer), Is.Empty);
            Assert.That(Balance(buyer), Is.EqualTo(before));
            Assert.That(YupiRules.GetCommission(100000, 2000000), Is.EqualTo(1000));
            var pay = new TradeRequest(TradeAction.Pay, id, amount: 10000, fee: 100);
            var result = Request(buyer, pay);
            Assert.That(result.Rejected, Is.False, result.Status);
            Assert.That(Request(buyer, pay).Rejected, Is.True);
            Assert.That(Balance(buyer), Is.EqualTo(before - 10100));
            Assert.That(Balance(seller), Is.EqualTo(sellerBefore + 10000));
            var yupi = entities.System<YupiSystem>();
            Assert.That(yupi.History(buyer).Single().Fee, Is.EqualTo(100));
            Assert.That(yupi.History(seller).Single().Incoming, Is.True);
            Assert.That(yupi.History(seller).Single().Amount, Is.EqualTo(10000));
            Assert.That(Request(seller, new TradeRequest(TradeAction.Close, id)).Posts, Is.Empty);
            Assert.That(YupiRules.GetCommission(3000000, YupiRules.LowRateLimit), Is.EqualTo(50000));
            Assert.That(new TradeOffer(TradeCategory.Buy, "A", "", "B", "C", 2, int.MaxValue).IsValid(), Is.False);
        });
        await server.RemoveDummySession(second);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LayoutAndFreight()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var products = pair.Server.ResolveDependency<IPrototypeManager>();
            var goods = new HashSet<EntProtoId>();
            foreach (var port in new[] { "TradeMall", "Baikal", "Depot", "DepotAlt" })
            {
                var machine = entities.SpawnEntity("VendingMachineTrader" + port, map.GridCoords);
                var vendor = entities.GetComponent<VendingMachineComponent>(machine);
                Assert.That(vendor.RequiresCash, Is.True);
                var local = entities.SpawnEntity("CargoChute" + port, map.GridCoords);
                var intake = entities.GetComponent<DispenserComponent>(local);
                var inventory = products.Index(vendor.PackPrototypeId).StartingInventory;
                Assert.That(inventory.ContainsKey("PaperWrittenDispenserInstructions"), Is.True, port);
                Assert.That(intake.DefaultItem, Is.Not.Null.And.Not.Empty, port);
                foreach (var id in inventory.Keys.Where(id => id.Id.StartsWith("TradeGood", System.StringComparison.Ordinal)))
                {
                    goods.Add(id);
                    Assert.That(intake.Inventory.ContainsKey(id), Is.False, id.Id);
                    Assert.That(entities.System<PricingSystem>().GetEstimatedVendPrice(products.Index(id)),
                        Is.Positive, id.Id);
                }
                entities.DeleteEntity(local);
                entities.DeleteEntity(machine);
            }
            Assert.That(goods.Count, Is.EqualTo(16));

            foreach (var (id, cost, seconds) in new[]
                     {
                         ("CrateTradeSecureNormal", 1000, 2700),
                         ("CrateTradeSecureHigh", 2000, 1350),
                     })
            {
                var product = products.Index<CargoProductPrototype>(id);
                Assert.That(product.Cost, Is.EqualTo(cost));
                var crate = entities.SpawnEntity(product.Product, map.GridCoords);
                var trade = entities.GetComponent<Content.Shared._NF.Trade.TradeCrateComponent>(crate);
                Assert.That(trade.ExpressDeliveryDuration, Is.EqualTo(System.TimeSpan.FromSeconds(seconds)));
                Assert.That(trade.ExpressDeliveryTime, Is.Not.Null);
                entities.DeleteEntity(crate);
            }
        });
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            Assert.That(ui.GetUIController<Content.Client._LuaM.Chat.RadioKeysUIController>().Channels()
                .Any(c => c.ID == "LuaMTrade"), Is.True);
            using var bank = new Content.Client._LuaM.Yupi.YupiUiFragment();
            bank.UpdateState(new YupiUiState("ABCDEF", 100000, 2000000, System.TimeSpan.Zero,
                history: new[] { new YupiEntry(System.TimeSpan.Zero, "ZZZZZZ", 100000, 1000, false) }));
            Assert.That(bank.FindControl<BoxContainer>("HistoryBox").ChildCount, Is.EqualTo(1));
            bank.FindControl<LineEdit>("CodeInput").Text = "ZZZZZZ";
            bank.FindControl<LineEdit>("AmountInput").Text = "100000";
            bank.UpdateState(new YupiUiState("ABCDEF", 100000, 2000000, System.TimeSpan.Zero));
            Assert.That(bank.FindControl<Button>("SendButton").Disabled, Is.True);
            bank.UpdateState(new YupiUiState("ABCDEF", 101000, 2000000, System.TimeSpan.Zero));
            Assert.That(bank.FindControl<Button>("SendButton").Disabled, Is.False);
            using var board = new TradeBoard(_ => { }, () => { });
            var now = pair.Client.ResolveDependency<IGameTiming>().CurTime;
            var offer = new TradeOffer(TradeCategory.Sell, "Glass", "[bold]Test", "Depot", "Trade", 10, 1000);
            var post = new TradePost(1, offer, "Seller", "SELLER", now + System.TimeSpan.FromMinutes(30));
            var job = new TradeOffer(TradeCategory.Request, "Escort", "Route\nTerms", "", "Radio", 1, 8000);
            Assert.That(job.IsValid(), Is.True);
            var second = new TradePost(2, job, "Owner", "OWNERS", post.Expires);
            board.Apply(new TradeState(new List<TradePost> { post, second }, "BUYERS", 20000, 2000000, "OK", false));
            var third = new TradePost(3, offer, "New", "NEWONE", post.Expires);
            board.Apply(new TradeState(new List<TradePost> { third, second }, "BUYERS", 20000, 2000000, "OK", false));
            board.Apply(new TradeState(new List<TradePost>(), "BUYERS", 20000, 2000000, "OK", false));
            board.Apply(new TradeState(new List<TradePost> { third, second }, "BUYERS", 20000, 2000000, "OK", false));
            var size = new Vector2(350, 420);
            board.Measure(size);
            board.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
            Assert.That(board.DesiredSize.X, Is.LessThanOrEqualTo(350));
        });
        await pair.CleanReturnAsync();
    }
}
