/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using System.Linq;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Materials;
using Content.Shared._FarHorizons.Power.Generation.FissionGenerator;
using System.Threading.Tasks;
using Content.Server._NF.Bank;
using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Server.RoundEnd;
using Content.Server.Mind;
using Content.Server.Roles.Jobs;
using Content.Shared._Mono.CCVar;
using Robust.Shared.Configuration;
using Content.Server.Stack;
using Content.Shared._LuaM.Contracts;
using Content.Shared.Cargo;
using Content.Shared.GameTicking;
using Content.Shared.Preferences;
using Content.Shared.Stacks;
using Robust.Server.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._LuaM.Contracts;

public sealed partial class SupplyContractSystem : EntitySystem
{
    [Dependency] private MindSystem _minds = default!;
    [Dependency] private JobSystem _jobs = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private CargoSystem _cargo = default!;
    [Dependency] private PricingSystem _pricing = default!;
    [Dependency] private StackSystem _stack = default!;
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IServerPreferencesManager _prefs = default!;
    [Dependency] private IServerDbManager _db = default!;
    [Dependency] private ISharedPlayerManager _players = default!;
    [Dependency] private IPrototypeManager _protos = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private RoundEndSystem _end = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;

    private readonly record struct Account(NetUserId User, int Slot);
    private sealed class Order(int id, SupplyContractPrototype template, int reward, int bond, int bonus, TimeSpan deadline)
    {
        public readonly int Id = id;
        public readonly SupplyContractPrototype Template = template;
        public readonly int Reward = reward;
        public readonly int Bond = bond;
        public readonly int Bonus = bonus;
        public TimeSpan Deadline = deadline;
        public Account? Owner;
    }

    private readonly List<Order> _orders = new();
    private readonly Dictionary<string, TimeSpan> _cooldown = new();
    private static readonly ProtoId<StackPrototype> Credits = "Credit";
    public const int Ceiling = 4_000_000;
    private int _available = Ceiling;
    private int _serial;
    private TimeSpan _next;
    private bool _closed;
    [Dependency] private SharedSolutionContainerSystem _solutions = default!;
    private readonly Dictionary<NetUserId, TimeSpan> _nextBrowse = new();
    private readonly HashSet<string> _singles = new();
    private readonly Dictionary<SupplyContractPrototype, (int Reward, int Bond, int Bonus)> _quotes = new();

    public bool IgnorePopulation { get; private set; }

    public void SetPopulationOverride(bool enabled)
    {
        if (IgnorePopulation == enabled)
            return;

        IgnorePopulation = enabled;
        // Rebuild only public offers. Never change a reservation or its deadline.
        foreach (var order in _orders.Where(o => o.Owner == null).ToArray())
        {
            _available += order.Bonus;
            _orders.Remove(order);
        }
        _nextBrowse.Clear();
        Log.Info($"Supply contract population override = {enabled}");
    }

    public override void Initialize()
    {
        SubscribeLocalEvent<CargoPalletConsoleComponent, ContractRequest>(OnRequest);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
        SubscribeLocalEvent<RoundEndMessageEvent>(_ => Close());
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            Close();
            _closed = false;
            IgnorePopulation = false;
            _cooldown.Clear();
            _nextBrowse.Clear();
            _available = Ceiling;
            _next = default;
        });
    }

    private void Close()
    {
        _closed = true;
        // A disconnected character may own several orders. Read and update their saved
        // balance only once so concurrent refunds cannot overwrite each other.
        foreach (var group in _orders.Where(o => o.Owner != null && o.Deadline > _time.CurTime)
                     .GroupBy(o => o.Owner!.Value))
            _ = Refund(group.Key, group.Sum(o => o.Bond));
        _orders.Clear();
    }

    private async Task Refund(Account owner, int amount)
    {
        try
        {
            var prefs = _prefs.GetPreferencesOrNull(owner.User) ??
                await _db.GetPlayerPreferencesAsync(owner.User, default);
            prefs = _prefs.GetPreferencesOrNull(owner.User) ?? prefs;
            if (prefs != null && prefs.Characters.TryGetValue(owner.Slot, out var character) &&
                character is HumanoidCharacterProfile profile && profile.BankBalance <= int.MaxValue - amount &&
                await _bank.TryBankDepositOffline(owner.User, prefs, profile, amount))
                return;
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());
        }
        Log.Error($"Contract refund failed: {owner}, {amount}");
    }

    public override void Update(float frameTime)
    {
        if (_closed || _time.CurTime < _next)
            return;

        // Warm up on the first server tick, after the pricing event bus is ready.
        EnsureCatalog();
        _next = _time.CurTime + TimeSpan.FromSeconds(30);
        Expire();
        _available = Math.Min(Ceiling - _orders.Sum(o => o.Bonus), _available + 25_000);
    }

    private void Expire()
    {
        foreach (var order in _orders.Where(o => o.Deadline <= _time.CurTime).ToArray())
            Remove(order, false);
    }

    private void Remove(Order order, bool delivered)
    {
        _orders.Remove(order);
        _cooldown[order.Template.ID] = _time.CurTime + TimeSpan.FromMinutes(5);
        if (!delivered)
            _available += order.Bonus;
        Log.Info($"Contract {order.Id} {order.Template.ID} owner={order.Owner} delivered={delivered} bond={order.Bond} reward={order.Reward}");
    }

    private bool Fits(SupplyContractPrototype template) =>
        _end.ShuttleTimeLeft is not { } left || left >= TimeSpan.FromMinutes(template.Minutes);

    private SupplyIndustry OnlineIndustries()
    {
        var online = SupplyIndustry.None;
        foreach (var session in _players.Sessions)
        {
            if (session.AttachedEntity is not { } body || !_minds.TryGetMind(body, out var mind, out _) ||
                !_jobs.MindTryGetJob(mind, out var job))
                continue;
            online |= job.ID switch
            {
                "MMCEmployee" or "MMCSecurity" or "MMCLiason" => SupplyIndustry.Mmc,
                "USSPCommissar" or "USSPSergeant" or "USSPRifleman" or
                    "VGInfanteer" or "VGLieutenant" or "VGCommander" => SupplyIndustry.Union,
                "Sheriff" or "Bailiff" or "SeniorOfficer" or "Deputy" or "Cadet" or "NFDetective" or
                    "PublicAffairsLiaison" or "TsfEngineer" or "TsfBorg" => SupplyIndustry.Tsf,
                "PDVAmbassador" or "PDVPrince" or "PirateCaptain" or "PirateFirstMate" or
                    "PDVDenasvar" or "Pirate" or "PDVInfiltrator" or "PdvBorg" or "PdvCivilian" => SupplyIndustry.Pdv,
                "StationRepresentative" or "SecurityGuard" or "StationTrafficController" => SupplyIndustry.Colossus,
                _ => SupplyIndustry.None,
            };
        }
        return online;
    }

    private bool Supported(SupplyContractPrototype t, SupplyIndustry online) =>
        IgnorePopulation || t.Industries.All(i => (online & i) == i);

    private static readonly EntProtoId Recorder = "ClothingBackpackDroneLootT22";
    private static readonly Dictionary<string, string> ExpeditionVariants = new()
    {
        ["WeaponShotgunEnforcerExpedition"] = "WeaponShotgunEnforcer",
        ["WeaponSubMachineGunWt550Expedition"] = "WeaponSubMachineGunWt550",
        ["WeaponSubMachineGunAtreidesExpedition"] = "WeaponSubMachineGunAtreides",
        ["WeaponSubMachineGunDrozdExpedition"] = "WeaponSubMachineGunDrozd",
    };

    private bool Eligible(SupplyContractPrototype template, SupplyIndustry online) =>
        (template.Medicines.Count == 0 || !_orders.Any(o => o.Template.Medicines.Count > 0)) &&
        (template.Tier != ContractTier.Bulk || !_orders.Any(o => o.Template.Tier == ContractTier.Bulk)) &&
        (!template.Items.ContainsKey(Recorder) || !_orders.Any(o => o.Template.Items.ContainsKey(Recorder))) &&
        Supported(template, online) &&
        (IgnorePopulation || template.MinPlayers <= _players.PlayerCount) && Fits(template) &&
        _cooldown.GetValueOrDefault(template.ID) <= _time.CurTime &&
        !_orders.Any(o => o.Template.ID == template.ID);

    private static readonly ProtoId<SupplyRatesPrototype> Rates = "LuaMProcurement";

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<SupplyContractPrototype>() || args.WasModified<SupplyRatesPrototype>() ||
            args.WasModified<StackPrototype>() || args.WasModified<EntityPrototype>() ||
            args.WasModified<MaterialPrototype>() || args.WasModified<ReagentPrototype>())
            _quotes.Clear();
    }

    private void EnsureCatalog()
    {
        if (_quotes.Count != 0)
            return;

        var rates = _protos.Index(Rates);
        _singles.Clear();
        _singles.UnionWith(ExpeditionVariants.Keys);
        _singles.Add("Jug");
        foreach (var template in _protos.EnumeratePrototypes<SupplyContractPrototype>())
        {
            _quotes.Add(template, CalculateQuote(template, rates));
            foreach (var id in template.Items.Keys)
                _singles.Add(id.ToString());
        }

        // Existing offers keep their original template, prices and eligible items across a reload.
        foreach (var order in _orders)
        {
            foreach (var id in order.Template.Items.Keys)
                _singles.Add(id.ToString());
        }
    }

    public (int Reward, int Bond, int Bonus) Quote(SupplyContractPrototype template)
    {
        EnsureCatalog();
        return _quotes[template];
    }

    private (int Reward, int Bond, int Bonus) CalculateQuote(SupplyContractPrototype template, SupplyRatesPrototype rates)
    {
        double market = 0;
        var procurement = checked(template.AnomalyCores * rates.AnomalyCore);
        foreach (var (type, count) in template.Goods)
        {
            if (rates.Goods.TryGetValue(type, out var rate))
                procurement = checked(procurement + rate * count);
            else
                market += _pricing.GetEstimatedPrice(_protos.Index(_protos.Index(type).Spawn)) * count;
        }
        foreach (var (type, count) in template.Items)
        {
            if (rates.Items.TryGetValue(type, out var rate))
                procurement = checked(procurement + rate * count);
            else
                market += _pricing.GetEstimatedPrice(_protos.Index(type)) * count;
        }
        foreach (var (type, count) in template.Medicines)
            procurement = checked(procurement + rates.Medicines[type] * count);
        return template.Quote(market, procurement);
    }

    private void Fill()
    {
        if (_orders.Count >= 6)
            return;

        var options = _quotes.Keys.ToList();
        var online = OnlineIndustries();
        _random.Shuffle(options);
        // Offer each eligible tier once before filling spare slots.
        var tiers = options.GroupBy(t => t.Tier).OrderBy(g => g.Key).ToArray();
        var first = tiers.Where(g => !_orders.Any(o => o.Template.Tier == g.Key))
            .Select(g => g.FirstOrDefault(t => Eligible(t, online))).OfType<SupplyContractPrototype>();
        foreach (var template in first.Concat(options))
        {
            if (_orders.Count >= 6)
                break;
            if (!Eligible(template, online) || _orders.Count(o => o.Template.Tier == template.Tier) >= 2)
                continue;

            var (reward, bond, bonus) = Quote(template);
            if (reward <= 0 || bonus <= 0 || bonus > _available)
                continue;

            _available -= bonus;
            _orders.Add(new Order(++_serial, template, reward, bond, bonus,
                _time.CurTime + TimeSpan.FromMinutes(template.Publication)));
        }
    }

    private void OnRequest(EntityUid uid, CargoPalletConsoleComponent console, ContractRequest msg)
    {
        if (msg.UiKey is not CargoPalletConsoleUiKey.Sale || _closed || !_players.TryGetSessionByEntity(msg.Actor, out var session) ||
            !_prefs.TryGetCachedPreferences(session.UserId, out var prefs))
            return;

        if (msg.Action == ContractAction.Browse)
        {
            if (_nextBrowse.GetValueOrDefault(session.UserId) > _time.CurTime)
            {
                _ui.ServerSendUiMessage(uid, CargoPalletConsoleUiKey.Sale,
                    new ContractBoard(new(), Loc.GetString("contract-cooldown")), msg.Actor);
                return;
            }
            _nextBrowse[session.UserId] = _time.CurTime + TimeSpan.FromSeconds(1);
        }

        // Reject stale action spam before the relatively expensive pallet lookup.
        if (msg.Action != ContractAction.Browse && _orders.Count > 0 && !_orders.Any(o => o.Id == msg.Id))
        {
            _ui.ServerSendUiMessage(uid, CargoPalletConsoleUiKey.Sale,
                new ContractBoard(new(), Loc.GetString("contract-stale")), msg.Actor);
            return;
        }

        var account = new Account(session.UserId, prefs.SelectedCharacterIndex);
        var goods = new List<EntityUid>();
        var cards = new List<ContractCard>();
        var status = "contract-unavailable";
        string? hint = null;
        EnsureCatalog();
        if (_cargo.GetContractCargo((uid, console), goods, _singles))
        {
            var index = IndexCargo(goods, out hint);
            Expire();
            Fill();
            status = "contract-help";
            if (msg.Action != ContractAction.Browse)
            {
                var order = _orders.Find(o => o.Id == msg.Id);
                status = order == null ? "contract-stale" : Act(uid, msg, account, order, index);
            }

            foreach (var order in _orders.OrderByDescending(o => o.Owner == account))
            {
                if (order.Owner != null && order.Owner != account)
                    continue;

                var t = order.Template;
                var lines = new List<ContractLine>();
                Plan(t, index, lines);
                var seconds = (int)Math.Ceiling((order.Deadline - _time.CurTime).TotalSeconds);
                cards.Add(new ContractCard(order.Id, Loc.GetString(t.Name), t.Tier, lines,
                    order.Owner == account, order.Reward, order.Bond, seconds, t.Minutes, t.Client, Loc.GetString(t.Brief)));
            }
        }
        var message = Loc.GetString(status);
        if (status == "contract-help" && cards.Any(c => c.Lines.Exists(l => l.Icon == "Jug")) && hint != null)
            message = Loc.GetString(hint);
        _ui.ServerSendUiMessage(uid, CargoPalletConsoleUiKey.Sale, new ContractBoard(cards, message), msg.Actor);
    }

    // One snapshot per request. Never reuse entity references across delivery requests.
    internal sealed class Stock
    {
        public int Count;
        public readonly List<(EntityUid Item, int Count)> Lots = new();
    }

    internal Dictionary<string, Stock> IndexCargo(List<EntityUid> goods, out string? hint)
    {
        hint = null;
        var index = new Dictionary<string, Stock>();
        foreach (var item in goods)
        {
            if (MetaData(item).EntityPrototype is not { } proto)
                continue;

            var count = 1;
            string key;
            if (TryComp<StackComponent>(item, out var stack))
            {
                count = stack.Count;
                key = "stack/" + stack.StackTypeId;
            }
            else if (proto.ID == "Jug" || proto.Parents?.Contains("Jug") == true)
            {
                if (!_solutions.TryGetSolution(item, "beaker", out _, out var solution) ||
                    solution.Volume != 200 || solution.Contents.Count != 1)
                {
                    hint = solution != null && solution.Contents.Count > 1 ? "contract-mixed" : "contract-partial";
                    continue;
                }
                key = "jug/" + solution.Contents[0].Reagent.Prototype;
            }
            else if (HasComp<Content.Shared.Anomaly.Components.AnomalyCoreComponent>(item))
                key = "core";
            else
            {
                if (TryComp<ReactorPartComponent>(item, out var rod))
                {
                    var fresh = _protos.Index(rod.Material).Properties;
                    if (rod.Melted || rod.MeltHealth < rod.MaxHealth ||
                        rod.Properties is { } p && (p.FissileIsotopes != fresh.FissileIsotopes ||
                        p.Radioactivity != fresh.Radioactivity || p.NeutronRadioactivity != fresh.NeutronRadioactivity))
                        continue;
                }
                key = ExpeditionVariants.GetValueOrDefault(proto.ID, proto.ID);
            }

            if (!index.TryGetValue(key, out var stock))
                index.Add(key, stock = new Stock());
            stock.Count += count;
            stock.Lots.Add((item, count));
        }
        return index;
    }

    private bool Plan(SupplyContractPrototype template, Dictionary<string, Stock> index,
        List<ContractLine>? lines, List<(EntityUid Item, int Count, Stock Stock)>? delivery = null)
    {
        var ready = true;
        void Match(string key, int need, string name, string icon, bool gun = false)
        {
            var stock = index.GetValueOrDefault(key);
            var have = stock?.Count ?? 0;
            lines?.Add(new ContractLine(name, have, need, icon, gun));
            if (stock == null || have < need)
            {
                ready = false;
                return;
            }
            if (delivery == null)
                return;
            foreach (var (item, count) in stock.Lots)
            {
                var take = Math.Min(need, count);
                delivery.Add((item, take, stock));
                need -= take;
                if (need == 0)
                    break;
            }
        }

        foreach (var (type, need) in template.Goods)
        {
            var icon = _protos.Index(type).Spawn;
            Match("stack/" + type, need, _protos.Index(icon).Name, icon.ToString());
        }
        foreach (var (type, need) in template.Items)
        {
            var prototype = _protos.Index(type);
            Match(prototype.ID, need, prototype.Name, prototype.ID, prototype.Components.ContainsKey("Gun"));
        }
        foreach (var (type, need) in template.Medicines)
            Match("jug/" + type, need, Loc.GetString("contract-jug", ("name", _protos.Index(type).LocalizedName)), "Jug");
        if (template.AnomalyCores > 0)
            Match("core", template.AnomalyCores, Loc.GetString("contract-core"), "AnomalyCoreGravityInert");
        return ready;
    }

    private string Act(EntityUid console, ContractRequest msg, Account account, Order order, Dictionary<string, Stock> index)
    {
        var t = order.Template;
        if (msg.Action == ContractAction.Reserve && order.Owner == null && order.Bond > 0 &&
            Fits(t) && Supported(t, OnlineIndustries()))
        {
            var medium = t.Tier == ContractTier.Medium;
            if (_orders.Count(o => o.Owner?.User == account.User &&
                (o.Template.Tier == ContractTier.Medium) == medium) >= (medium ? 2 : 1))
                return "contract-limit";
            if (!_config.GetCVar(MonoCVars.DepositEnabled) || !_bank.TryBankWithdraw(msg.Actor, order.Bond))
                return "contract-bank";

            order.Owner = account;
            order.Deadline = _time.CurTime + TimeSpan.FromMinutes(t.Minutes);
            Log.Info($"Contract {order.Id} reserved by {account} bond={order.Bond}");
            return "contract-reserved";
        }

        if (msg.Action == ContractAction.Cancel && order.Owner == account)
        {
            Remove(order, false);
            return "contract-cancelled";
        }

        if (msg.Action != ContractAction.Deliver || order.Bond > 0 && order.Owner != account)
            return "contract-stale";

        var plan = new List<(EntityUid Item, int Count, Stock Stock)>();
        if (!Plan(t, index, null, plan))
            return "contract-missing";

        if (order.Bond > 0 && (!_bank.TryGetBalance(msg.Actor, out var balance) ||
            balance > int.MaxValue - order.Bond || !_bank.TryBankDeposit(msg.Actor, order.Bond, false)))
            return "contract-bank";

        Remove(order, true);
        foreach (var (item, count, stock) in plan)
        {
            stock.Count -= count;
            if (!TryComp<StackComponent>(item, out var stack) || stack.Count == count)
                Del(item);
            else
                _stack.SetCount(item, stack.Count - count, stack);
        }
        _stack.Spawn(order.Reward, Credits, Transform(console).Coordinates);
        return "contract-paid";
    }
}
