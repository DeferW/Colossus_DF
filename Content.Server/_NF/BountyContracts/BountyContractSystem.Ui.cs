using System.Linq;
using Content.Server._NF.SectorServices;
using Content.Server.StationRecords;
using Content.Shared._NF.BountyContracts;
using Content.Shared.Access.Components;
using Content.Shared.CartridgeLoader;
using Content.Shared.IdentityManagement;
using Content.Shared.PDA;
using Content.Shared.StationRecords;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._NF.BountyContracts;

public sealed partial class BountyContractSystem
{
    [Dependency] SectorServiceSystem _sectorService = default!;
    [Dependency] IGameTiming _timing = default!;
    [Dependency] private Content.Server._LuaM.Yupi.YupiCartridgeSystem _tradeUi = default!; // LuaM
    private void InitializeUi()
    {
        SubscribeLocalEvent<BountyContractsCartridgeComponent, CartridgeUiReadyEvent>(OnUiReady);
        SubscribeLocalEvent<BountyContractsCartridgeComponent, CartridgeMessageEvent>(OnUiMessage);
    }

    /// <summary>
    ///     Show create contract menu on ui cartridge.
    /// </summary>
    private void CartridgeOpenCreateUi(Entity<BountyContractsCartridgeComponent> cartridge, EntityUid loaderUid, ProtoId<BountyContractCollectionPrototype> collection)
    {
        var state = GetCreateState(cartridge, collection);
        _cartridgeLoader.UpdateCartridgeUiState(loaderUid, state);
    }

    /// <summary>
    ///     Show list all contracts menu on ui cartridge.
    /// </summary>
    private void CartridgeOpenListUi(Entity<BountyContractsCartridgeComponent> cartridge, EntityUid loaderUid, ProtoId<BountyContractCollectionPrototype>? collection = null)
    {
        var state = GetListState(cartridge, loaderUid, collection);

        if (state == null)
            return;

        _cartridgeLoader.UpdateCartridgeUiState(loaderUid, state);
    }

    private void CartridgeRefreshListUi(Entity<BountyContractsCartridgeComponent> cartridge, EntityUid loaderUid, ProtoId<BountyContractCollectionPrototype>? collection = null)
    {
        // this will technically refresh it
        // by sending list state again
        CartridgeOpenListUi(cartridge, loaderUid, collection);
    }

    private BountyContractListUiState? GetListState(Entity<BountyContractsCartridgeComponent> cartridge, EntityUid loaderUid, ProtoId<BountyContractCollectionPrototype>? collection = null)
    {
        // Set the cartridge's collection if requested.
        if (collection != null)
            cartridge.Comp.Collection = collection;

        var contracts = GetPermittedContracts(cartridge, loaderUid, out var newCollection).ToList();
        if (newCollection == null)
            return null;

        var isAllowedCreate = newCollection.Value.Id != "Public" && HasWriteAccess(loaderUid, newCollection.Value); // LuaM
        var isAllowedRemove = HasDeleteAccess(loaderUid, newCollection.Value);

        if (cartridge.Comp.Collection != newCollection)
            cartridge.Comp.Collection = newCollection;

        // LuaM-start
        var collections = GetReadableCollections(loaderUid);
        if (newCollection.Value.Id != "Public")
            collections.RemoveAll(id => id.Id == "Public");
        // LuaM-end
        return new BountyContractListUiState(newCollection.Value, collections, contracts, isAllowedCreate, isAllowedRemove, GetNetEntity(loaderUid), cartridge.Comp.NotificationsEnabled);
    }

    private BountyContractCreateUiState GetCreateState(Entity<BountyContractsCartridgeComponent> cartridge, ProtoId<BountyContractCollectionPrototype> collection)
    {
        var bountyTargets = new HashSet<BountyContractTargetInfo>();
        var vessels = new HashSet<string>();

        // TODO: This will show all Stations, not only NT stations
        // TODO: Register all NT characters in some cache component on main station?
        var allStations = EntityQueryEnumerator<StationRecordsComponent, MetaDataComponent>();
        while (allStations.MoveNext(out var uid, out _, out var meta))
        {
            // get station IC name - its vessel name
            var name = meta.EntityName;
            vessels.Add(name);

            // get all characters registered on this station
            var icRecords = _records.GetRecordsOfType<GeneralStationRecord>(uid);
            foreach (var (_, icRecord) in icRecords)
            {
                var target = new BountyContractTargetInfo
                {
                    Name = icRecord.Name,
                    DNA = icRecord.DNA
                };

                // hashset will check if record is unique based on DNA field
                bountyTargets.Add(target);
            }
        }

        return new BountyContractCreateUiState(collection, bountyTargets.ToList(), vessels.ToList());
    }

    private void OnUiReady(EntityUid uid, BountyContractsCartridgeComponent component, CartridgeUiReadyEvent args)
    {
        // LuaM-start
        if (!_tradeUi.OpenContracts(args.Loader))
            CartridgeOpenListUi((uid, component), args.Loader);
        // LuaM-end
    }

    private void OnUiMessage(EntityUid uid, BountyContractsCartridgeComponent component, CartridgeMessageEvent args)
    {
        // LuaM-start
        if (args is Content.Shared._LuaM.Trade.TradeRequest trade)
        {
            var loader = GetEntity(args.LoaderUid);
            if (trade.Action == Content.Shared._LuaM.Trade.TradeAction.Exit)
                CartridgeOpenListUi((uid, component), loader, new ProtoId<BountyContractCollectionPrototype>("Command"));
            else if (_tradeUi.OpenContracts(loader, trade) &&
                     trade is { Action: Content.Shared._LuaM.Trade.TradeAction.Save, Id: 0, Offer: { } offer })
                NotifyPublicContract(loader, offer);
            return;
        }
        // LuaM-end
        if (args is BountyContractCommandMessageEvent command)
            OnCommandMessage((uid, component), ref command);
        else if (args is BountyContractTryRemoveMessageEvent remove)
            OnTryRemoveMessage((uid, component), ref remove);
        else if (args is BountyContractTryCreateMessageEvent create)
            OnTryCreateMessage((uid, component), ref create);
    }

    // LuaM-start
    private void NotifyPublicContract(EntityUid source, Content.Shared._LuaM.Trade.TradeOffer offer)
    {
        var title = Loc.GetString("trade-notify");
        var text = Loc.GetString("trade-notice", ("title", offer.Title),
            ("category", Loc.GetString("trade-cat-" + offer.Category.ToString().ToLowerInvariant())),
            ("price", offer.Total == 0 ? Loc.GetString("trade-negotiable") : Content.Shared._NF.Bank.BankSystemExtensions.ToSpesoString(offer.Total)));
        var query = EntityQueryEnumerator<CartridgeLoaderComponent>();
        while (query.MoveNext(out var loader, out var comp))
        {
            if (loader != source && HasComp<Robust.Shared.Player.ActorComponent>(Transform(loader).ParentUid) &&
                _cartridgeLoader.TryGetProgram<BountyContractsCartridgeComponent>(loader, out _, out var app, true, comp) &&
                app.NotificationsEnabled)
                _cartridgeLoader.SendNotification(loader, title, text, comp);
        }
    }
    // LuaM-end

    private void OnCommandMessage(Entity<BountyContractsCartridgeComponent> cartridge, ref BountyContractCommandMessageEvent args)
    {
        switch (args.Command)
        {
            case BountyContractCommand.OpenCreateUi:
                CartridgeOpenCreateUi(cartridge, GetEntity(args.LoaderUid), args.Collection);
                break;
            case BountyContractCommand.CloseCreateUi:
                CartridgeOpenListUi(cartridge, GetEntity(args.LoaderUid), args.Collection);
                break;
            case BountyContractCommand.RefreshList:
                CartridgeRefreshListUi(cartridge, GetEntity(args.LoaderUid), args.Collection);
                break;
            case BountyContractCommand.ToggleNotifications:
                cartridge.Comp.NotificationsEnabled = !cartridge.Comp.NotificationsEnabled;
                CartridgeRefreshListUi(cartridge, GetEntity(args.LoaderUid), args.Collection); // Force UI udpate
                break;
            default:
                return; //TODO: print to log?
        }
    }

    private void OnTryRemoveMessage(Entity<BountyContractsCartridgeComponent> cartridge, ref BountyContractTryRemoveMessageEvent args)
    {
        var loader = GetEntity(args.LoaderUid);

        // Check the delete access for the user on this collection.
        if (TryRemoveBountyContract(loader, args.Actor, args.ContractId))
            CartridgeRefreshListUi(cartridge, loader);
    }

    private void OnTryCreateMessage(Entity<BountyContractsCartridgeComponent> cartridge, ref BountyContractTryCreateMessageEvent args)
    {
        var loader = GetEntity(args.LoaderUid);

        if (!cartridge.Comp.CreateEnabled && _timing.CurTime < cartridge.Comp.NextCreate) // LuaM
            return;

        var c = args.Contract;
        if (c.Collection.Id == "Public") // LuaM: public contracts use the shared player board.
            return;
        var author = Identity.Name(args.Actor, EntityManager);

        // Try to post a bounty. If it works, update the requester's UI.
        if (TryCreateBountyContract(c.Collection, c.Category, c.Name, c.Reward, loader, args.Actor, c.Description, c.Vessel, c.DNA, author) != null)
        {
            cartridge.Comp.CreateEnabled = false;
            cartridge.Comp.NextCreate = _timing.CurTime + TimeSpan.FromSeconds(cartridge.Comp.CreateCooldown);

            CartridgeOpenListUi(cartridge, loader);
        }
    }
}
