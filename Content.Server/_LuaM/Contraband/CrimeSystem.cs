using Content.Server._NF.Bank;
using Content.Server.Chat.Systems;
using Content.Server.GameTicking;
using Content.Server.Power.EntitySystems;
using Content.Server.Radio.EntitySystems;
using Content.Shared._LuaM.Contraband;
using Content.Shared._NF.Bank;
using Content.Shared._NF.Bank.BUI;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Examine;
using Content.Shared.GameTicking;
using Content.Shared.Item.ItemToggle.Components;
using Content.Shared.Radio;
using Robust.Server.GameObjects;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._LuaM.Contraband;

public sealed partial class CrimeSystem : EntitySystem
{
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private RadioSystem _radio = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private IGameTiming _clock = default!;

    private const int Threshold = 5_000_000;
    private static readonly TimeSpan MinimumTime = TimeSpan.FromHours(3);
    private static readonly SoundPathSpecifier Beep = new("/Audio/Items/locator_beep.ogg");
    private readonly Queue<string> _log = new();
    private double _turnover;
    private long _civil, _military;
    private int _sales;
    private bool _declared;
    private TimeSpan _nextScan;
    private int _minutes = -1;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _turnover = _civil = _military = _sales = 0;
            _declared = false;
            _minutes = -1;
            _log.Clear();
        });
        SubscribeLocalEvent<EconomicContrabandComponent, ExaminedEvent>((uid, comp, args) =>
            args.PushMarkup(Loc.GetString(comp.Military ? "crime-examine-military" : "crime-examine-civil")));
        SubscribeLocalEvent<IllegalResearchComponent, ExaminedEvent>((uid, comp, args) =>
            args.PushMarkup(Loc.GetString("crime-examine-server")));
        Subs.BuiEvents<CrimeConsoleComponent>(CrimeUiKey.Key, subs =>
        {
            subs.Event<BoundUIOpenedEvent>(OnOpen);
            subs.Event<DeclareRogerWar>(OnDeclare);
        });
    }

    private void OnOpen(Entity<CrimeConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        if (!_access.IsAllowed(args.Actor, ent.Owner))
        {
            _ui.CloseUi(ent.Owner, CrimeUiKey.Key, args.Actor);
            return;
        }
        SendState(ent.Owner);
    }

    private void OnDeclare(Entity<CrimeConsoleComponent> ent, ref DeclareRogerWar args)
    {
        if (_declared || _turnover < Threshold || _ticker.RoundDuration() < MinimumTime ||
            !this.IsPowered(ent.Owner, EntityManager) || !Transform(ent).Anchored ||
            !_ui.IsUiOpen(ent.Owner, CrimeUiKey.Key, args.Actor) ||
            !_access.IsAllowed(args.Actor, ent.Owner))
            return;

        if (!_access.FindAccessTags(args.Actor).Contains("ColossusCommand"))
        {
            EntityManager.System<Content.Shared.Popups.SharedPopupSystem>().PopupEntity(
                Loc.GetString("crime-command-only"), ent.Owner, args.Actor);
            return;
        }

        _declared = true;
        _chat.DispatchGlobalAnnouncement(Loc.GetString("crime-war"), Loc.GetString("crime-admin"));
        Log.Info($"{ToPrettyString(args.Actor)} declared war on Roger at {ToPrettyString(ent.Owner)}");
        Refresh();
    }

    public void Record(EntityUid source, ContrabandSale sale)
    {
        if (sale.Total <= 0)
            return;
        var before = _turnover;
        _turnover += sale.Total;
        _sales++;
        var place = Transform(source).GridUid is { } grid ? Name(grid) : Name(source);
        _civil += Fine(source, place, false, sale.CivilSales, sale.CivilFine);
        _military += Fine(source, place, true, sale.MilitarySales, sale.MilitaryFine);
        if (before < Threshold && _turnover >= Threshold)
            Notify(source, SectorBankAccount.Frontier, Loc.GetString("crime-threshold"));

        Refresh();
    }

    private int Fine(EntityUid source, string place, bool military, double value, double penalty)
    {
        if (value <= 0)
            return 0;

        var account = military ? SectorBankAccount.Nfsd : SectorBankAccount.Frontier;
        var reason = military ? LedgerEntryType.TSFMCPenalties : LedgerEntryType.ColonialOutpostPenalties;
        var amount = (int) Math.Clamp(penalty, 1, int.MaxValue);
        var taken = _bank.TryGetBalance(account, out var balance) ? Math.Clamp(balance, 0, amount) : 0;
        if (taken > 0 && !_bank.TrySectorWithdraw(account, taken, reason))
            taken = 0;

        var price = (int) Math.Min(value, int.MaxValue);
        var agency = Loc.GetString(military ? "crime-tsf" : "crime-colossus");
        var text = Loc.GetString("crime-radio", ("agency", agency), ("place", place),
            ("value", BankSystemExtensions.ToSpesoString(price)),
            ("fine", BankSystemExtensions.ToSpesoString(amount)));
        if (taken < amount)
            text += " " + Loc.GetString("luam-tsf-fine-partial", ("taken", BankSystemExtensions.ToSpesoString(taken)));
        Notify(source, account, text);

        if (_log.Count == 30)
            _log.Dequeue();
        _log.Enqueue($"{_ticker.RoundDuration():hh\\:mm}    {agency}    {price:N0} ¤    {place}");
        return taken;
    }

    private void Notify(EntityUid source, SectorBankAccount account, string text)
    {
        var query = EntityQueryEnumerator<StationBankATMComponent>();
        while (query.MoveNext(out var uid, out var atm))
        {
            if (atm.Account != account)
                continue;
            source = uid;
            break;
        }
        ProtoId<RadioChannelPrototype> channel = account == SectorBankAccount.Nfsd ? "Nfsd" : "Security";
        _radio.SendRadioMessage(source, text, channel, source);
    }

    private int MinutesLeft => Math.Max(0, (int) Math.Ceiling((MinimumTime - _ticker.RoundDuration()).TotalMinutes));

    private void Refresh()
    {
        var query = EntityQueryEnumerator<CrimeConsoleComponent>();
        while (query.MoveNext(out var uid, out _))
            if (_ui.IsUiOpen(uid, CrimeUiKey.Key))
                SendState(uid);
    }

    private void SendState(EntityUid uid)
    {
        var entries = _log.ToArray();
        Array.Reverse(entries);
        _ui.SetUiState(uid, CrimeUiKey.Key, new CrimeState((int) Math.Min(100, _turnover * 100 / Threshold),
            (long) _turnover, _civil, _military, _sales, string.Join("\n", entries), _declared, MinutesLeft));
    }

    public override void Update(float frameTime)
    {
        if (_clock.CurTime < _nextScan)
            return;
        _nextScan = _clock.CurTime + TimeSpan.FromSeconds(1);

        if (!_declared && _turnover >= Threshold && _minutes != MinutesLeft)
        {
            _minutes = MinutesLeft;
            Refresh();
        }

        var detectors = EntityQueryEnumerator<ResearchDetectorComponent, ItemToggleComponent>();
        while (detectors.MoveNext(out var detector, out _, out var toggle))
        {
            if (!toggle.Activated)
                continue;
            var location = _transform.GetMapCoordinates(detector);
            var servers = EntityQueryEnumerator<IllegalResearchComponent>();
            while (servers.MoveNext(out var server, out _))
            {
                if (!this.IsPowered(server, EntityManager) ||
                    !location.InRange(_transform.GetMapCoordinates(server), 250f))
                    continue;
                _audio.PlayPvs(Beep, detector, AudioParams.Default.WithMaxDistance(2f).WithVolume(-8));
                break;
            }
        }
    }
}
