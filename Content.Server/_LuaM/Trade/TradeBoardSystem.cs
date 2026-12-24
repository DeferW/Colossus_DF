/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using System.Linq;
using Content.Server._LuaM.Yupi;
using Content.Server._NF.Bank;
using Content.Shared._LuaM.Trade;
using Content.Shared._LuaM.Yupi;
using Content.Shared.GameTicking;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._LuaM.Trade;

public sealed partial class TradeBoardSystem : EntitySystem
{
    [Dependency] private IGameTiming _time = default!;
    [Dependency] private ISharedPlayerManager _players = default!;
    [Dependency] private YupiSystem _yupi = default!;
    [Dependency] private BankSystem _bank = default!;

    [Dependency] private Content.Server.Administration.Logs.IAdminLogManager _audit = default!;

    private sealed record Entry(TradePost Post, EntityUid Seller, NetUserId User);
    private readonly Dictionary<int, Entry> _entries = new();
    private readonly Dictionary<NetUserId, TimeSpan> _nextPost = new();
    private int _serial;

    public override void Initialize()
    {
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _entries.Clear();
            _nextPost.Clear();
        });
    }

    private bool Available(Entry entry) =>
        _players.TryGetSessionByEntity(entry.Seller, out var session) && session.UserId == entry.User &&
        _yupi.HasCode(entry.Seller, entry.Post.Code);

    public TradeState Process(EntityUid actor, TradeRequest request,
        Func<EntityUid, string, int, YupiTransferResult> transfer)
    {
        if (!_players.TryGetSessionByEntity(actor, out var session) ||
            !_bank.TryGetBalance(actor, out _) || _yupi.GetOrCreateCode(actor) is not { Length: > 0 } code)
            return new TradeState(new(), "", 0, 0, Loc.GetString("yupi-no-account"), true);

        var now = _time.CurTime;
        foreach (var (id, entry) in _entries.ToArray())
        {
            if (entry.Post.Expires <= now || Deleted(entry.Seller))
                _entries.Remove(id);
        }

        var user = session.UserId;
        TradeState Result(string key, bool error = false)
        {
            _bank.TryGetBalance(actor, out var balance);
            var posts = _entries.Values.Where(Available).Select(e => e.Post).OrderByDescending(p => p.Id).ToList();
            return new TradeState(posts, code, balance, _yupi.GetLowRateRemaining(user), Loc.GetString(key), error);
        }

        if (request.Action == TradeAction.Browse)
            return Result("trade-help");

        _entries.TryGetValue(request.Id, out var old);
        if (request.Action == TradeAction.Pay)
        {
            if (old == null || !Available(old) || old.User == user || old.Post.Offer.Category is TradeCategory.Buy or TradeCategory.Request or TradeCategory.Crew ||
                request.Amount <= 0 || old.Post.Offer.Total > 0 && request.Amount != old.Post.Offer.Total)
                return Result("trade-stale", true);

            if (request.Fee != YupiRules.GetCommission(request.Amount, _yupi.GetLowRateRemaining(user)))
                return Result("trade-fee-changed", true);

            var result = transfer(actor, old.Post.Code, request.Amount);
            return result == YupiTransferResult.Success
                ? Result("trade-paid")
                : Result(YupiCartridgeSystem.GetErrorLoc(result), true);
        }

        if (request.Id != 0 && (old == null || old.User != user || old.Post.Code != code))
            return Result("trade-stale", true);
        if (request.Action == TradeAction.Close && old != null)
        {
            _entries.Remove(request.Id);
            _audit.Add(Content.Shared.Database.LogType.BountyContractRemoved,
                $"{ToPrettyString(actor):actor} closed public contract {request.Id}");
            return Result("trade-closed");
        }
        if (request.Action != TradeAction.Save || request.Offer is not { } offer || !offer.IsValid())
            return Result("trade-invalid", true);
        if (old == null && (_entries.Count >= 100 || _entries.Values.Count(e => e.User == user) >= 3))
            return Result("trade-limit", true);
        if (_nextPost.GetValueOrDefault(user) > now)
            return Result("trade-wait", true);

        // Edits invalidate every outstanding payment preview for the previous terms.
        _entries.Remove(request.Id);
        var post = new TradePost(++_serial, offer, Name(actor), code,
            old?.Post.Expires ?? now + TimeSpan.FromMinutes(30));
        _entries.Add(post.Id, new Entry(post, actor, user));
        _nextPost[user] = now + TimeSpan.FromSeconds(5);
        _audit.Add(Content.Shared.Database.LogType.BountyContractCreated,
            $"{ToPrettyString(actor):actor} posted public contract {post.Id} (previous {request.Id}) ({offer.Category}): {offer.Title}, {offer.Quantity} x {offer.Price}, {offer.Details.Replace('\n', ' ')}, {offer.Place}, {offer.Contact}");
        return Result("trade-saved");
    }
}
