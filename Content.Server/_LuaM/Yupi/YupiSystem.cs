using Content.Server._NF.Bank;
using Content.Server.Administration.Logs;
using Content.Shared._LuaM.Yupi;
using Content.Shared._Mono.CCVar;
using Content.Shared._Mono.Traits.Physical;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Database;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._LuaM.Yupi;

public enum YupiTransferResult : byte
{
    Success,
    InvalidAmount,
    InvalidTarget,
    SelfTransfer,
    NoAccount,
    TargetUnavailable,
    InsufficientFunds,
    Cooldown,
    Disabled,
}

public sealed partial class YupiSystem : EntitySystem
{
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IAdminLogManager _adminLogger = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private IRobustRandom _random = default!;

    private readonly Dictionary<NetUserId, Queue<(TimeSpan Time, int Amount)>> _sent = new();

    private readonly Dictionary<EntityUid, Queue<YupiEntry>> _history = new();

    public YupiEntry[] History(EntityUid account) =>
        _history.TryGetValue(account, out var entries) ? entries.ToArray() : Array.Empty<YupiEntry>();

    private void Record(EntityUid owner, YupiEntry entry)
    {
        if (!_history.TryGetValue(owner, out var entries))
            _history[owner] = entries = new Queue<YupiEntry>();
        if (entries.Count == 50)
            entries.Dequeue();
        entries.Enqueue(entry);
    }

    private readonly Dictionary<NetUserId, TimeSpan> _lastTransfer = new();

    // LuaM-start
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _history.Clear();
            _sent.Clear();
            _lastTransfer.Clear();
        });
    }
    // LuaM-end

    public string GetOrCreateCode(EntityUid mob)
    {
        if (!HasComp<BankAccountComponent>(mob) || HasComp<IronmanComponent>(mob))
            return string.Empty;

        var account = EnsureComp<YupiAccountComponent>(mob);
        if (account.Code == string.Empty)
            account.Code = GenerateUniqueCode();

        return account.Code;
    }

    // LuaM-start
    public bool HasCode(EntityUid mob, string code) =>
        TryComp<YupiAccountComponent>(mob, out var account) && account.Code == code;
    // LuaM-end

    public bool TryFindByCode(string code, out EntityUid mob)
    {
        var query = EntityQueryEnumerator<YupiAccountComponent>();
        while (query.MoveNext(out var uid, out var account))
        {
            if (account.Code != code)
                continue;

            mob = uid;
            return true;
        }

        mob = default;
        return false;
    }

    public TimeSpan GetNextTransferTime(NetUserId user)
    {
        return _lastTransfer.TryGetValue(user, out var last) ? last + YupiRules.Cooldown : TimeSpan.Zero;
    }

    public int GetLowRateRemaining(NetUserId user)
    {
        if (!_sent.TryGetValue(user, out var sent))
            return YupiRules.LowRateLimit;

        var cutoff = _timing.CurTime - YupiRules.LowRateWindow;
        while (sent.Count > 0 && sent.Peek().Time <= cutoff)
            sent.Dequeue();

        long total = 0;
        foreach (var (_, amount) in sent)
            total += amount;

        if (sent.Count == 0)
            _sent.Remove(user);

        return (int)Math.Max(0, YupiRules.LowRateLimit - total);
    }

    public YupiTransferResult TryTransfer(EntityUid sender,
        string targetCode,
        int amount,
        out EntityUid target,
        out int commission,
        out int received)
    {
        target = default;
        commission = 0;
        received = 0;

        if (amount <= 0)
            return YupiTransferResult.InvalidAmount;

        if (!_cfg.GetCVar(MonoCVars.DepositEnabled))
            return YupiTransferResult.Disabled;

        if (!_player.TryGetSessionByEntity(sender, out var senderSession))
            return YupiTransferResult.InsufficientFunds;

        if (HasComp<IronmanComponent>(sender))
            return YupiTransferResult.NoAccount;

        var user = senderSession.UserId;
        var now = _timing.CurTime;
        if (now < GetNextTransferTime(user))
            return YupiTransferResult.Cooldown;

        targetCode = YupiRules.NormalizeCode(targetCode);
        if (!YupiRules.IsValidCode(targetCode) || !TryFindByCode(targetCode, out target))
            return YupiTransferResult.InvalidTarget;

        if (target == sender)
            return YupiTransferResult.SelfTransfer;

        if (HasComp<IronmanComponent>(target))
            return YupiTransferResult.InvalidTarget;

        if (!HasComp<BankAccountComponent>(target) || !_bank.TryGetBalance(target, out var targetBalance))
            return YupiTransferResult.TargetUnavailable;

        commission = (int) YupiRules.GetCommission(amount, GetLowRateRemaining(user));
        var total = (long)amount + commission;
        if (total > int.MaxValue)
            return YupiTransferResult.InvalidAmount;
        if (!_bank.TryGetBalance(sender, out var balance) || balance < total)
            return YupiTransferResult.InsufficientFunds;
        if (targetBalance > int.MaxValue - amount)
            return YupiTransferResult.TargetUnavailable;

        if (!_bank.TryBankWithdraw(sender, (int)total))
            return YupiTransferResult.InsufficientFunds;

        // Transfers move already banked funds. Only the sender pays the YUPI fee.
        if (!_bank.TryBankDeposit(target, amount, tax: false))
        {
            if (!_bank.TryBankDeposit(sender, (int)total, tax: false))
                Log.Error($"YUPI refund failed for {ToPrettyString(sender)}: {total}");
            return YupiTransferResult.TargetUnavailable;
        }

        received = amount;
        Record(sender, new YupiEntry(now, targetCode, amount, commission, false));
        Record(target, new YupiEntry(now, GetOrCreateCode(sender), amount, 0, true));
        if (!_sent.TryGetValue(user, out var sent))
            _sent[user] = sent = new Queue<(TimeSpan, int)>();
        sent.Enqueue((now, amount));
        _lastTransfer[user] = now;

        _adminLogger.Add(LogType.ATMUsage,
            LogImpact.Medium,
            $"{ToPrettyString(sender):actor} sent {amount} via YUPI to {ToPrettyString(target):subject} (fee {commission}, debited {total}, received {received})");

        return YupiTransferResult.Success;
    }

    private string GenerateUniqueCode()
    {
        Span<char> buffer = stackalloc char[YupiRules.CodeLength];
        string code;
        do
        {
            for (var i = 0; i < buffer.Length; i++)
                buffer[i] = YupiRules.CodeAlphabet[_random.Next(YupiRules.CodeAlphabet.Length)];

            code = new string(buffer);
        }
        while (TryFindByCode(code, out _));

        return code;
    }
}
