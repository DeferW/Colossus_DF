using System.Linq; // LuaM
using Content.Server.Cargo.Components;
using Content.Shared.Stacks;
using Content.Shared.Cargo;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Components;
using Content.Shared.Cargo.Events;
using Content.Shared.GameTicking;
using Robust.Shared.Map;
using Robust.Shared.Map.Components; // LuaM
using Robust.Shared.Audio;
using Content.Shared.Whitelist; // Frontier
using Content.Server._NF.Cargo.Components; // Frontier
using Content.Shared._NF.Bank.Components; // Frontier
using Content.Shared.Mobs;
using Robust.Shared.Containers; // Frontier
using Content.Shared._Mono.ItemTax.Components; // Mono
using Content.Server._NF.Bank;
using Content.Server._NF.Trade; // Mono
using Content.Shared._NF.Bank.BUI;
using Content.Shared._NF.Trade;
using Content.Shared.Mech.Components;
using Robust.Shared.Toolshed.Commands.Math;
using Content.Server._Mono.Store.Components;
using Content.Shared.FixedPoint;
using Robust.Shared.Prototypes;
using Content.Shared._Mono.Company;
using Content.Server._Mono.Store; // Mono
using Content.Server._LuaM.Contraband; // LuaM


namespace Content.Server.Cargo.Systems;

public sealed partial class CargoSystem
{
    /*
     * Handles cargo shuttle / trade mechanics.
     */

    // Frontier addition:
    // The maximum distance from the console to look for pallets.

    [Dependency] private CurrencyInjectionSystem _currencyInjection = default!;
    private const int DefaultPalletDistance = 8;

    private static readonly SoundPathSpecifier ApproveSound = new("/Audio/Effects/Cargo/ping.ogg");

    // LuaM-start
    [Dependency] private SharedMapSystem _palletMap = default!;
    private ulong _saleRevision;
    private const int SaleSearchRadius = 5;

    // Search a square, ordered once by straight-line distance between tile centres.
    private static readonly (Vector2i Offset, int DistanceSquared)[] SaleSearchTiles =
        (from x in Enumerable.Range(-SaleSearchRadius, 2 * SaleSearchRadius + 1)
         from y in Enumerable.Range(-SaleSearchRadius, 2 * SaleSearchRadius + 1)
         let distance = x * x + y * y
         orderby distance
         select (new Vector2i(x, y), distance)).ToArray();

    private void OnPalletMove(Entity<CargoPalletComponent> ent, ref MoveEvent args)
    {
        if (args.Entity.Comp1.Anchored && args.OldPosition != args.NewPosition)
            _saleRevision++;
    }

    private void PalletChanged<T>(Entity<CargoPalletComponent> ent, ref T args)
    {
        _saleRevision++;
    }

    private List<EntityUid> GetSalePallets(Entity<CargoPalletConsoleComponent> console, EntityUid grid)
    {
        var cache = console.Comp;
        var pads = cache.SalePads;
        var mapGrid = Comp<MapGridComponent>(grid);
        var origin = _palletMap.TileIndicesFor(grid, mapGrid, Transform(console).Coordinates);
        if (cache.SaleGrid == grid && cache.SaleTile == origin && cache.SaleRevision == _saleRevision)
            return pads;

        // Only topology is cached. Both sale paths still inspect current cargo.
        pads.Clear();
        var visited = new HashSet<Vector2i>();
        var pending = new Queue<Vector2i>();
        var pallets = GetEntityQuery<CargoPalletComponent>();
        // Seed every equally near group before following cardinal links beyond the square.
        var nearest = int.MaxValue;
        foreach (var (offset, distance) in SaleSearchTiles)
        {
            if (distance > nearest)
                break;

            Visit(origin + offset);
            if (pending.Count > 0)
                nearest = distance;
        }

        while (pending.TryDequeue(out var tile))
        {
            Visit(tile + new Vector2i(1, 0));
            Visit(tile + new Vector2i(-1, 0));
            Visit(tile + new Vector2i(0, 1));
            Visit(tile + new Vector2i(0, -1));
        }

        cache.SaleGrid = grid;
        cache.SaleTile = origin;
        cache.SaleRevision = _saleRevision;
        return pads;

        void Visit(Vector2i next)
        {
            if (!visited.Add(next))
                return;

            var count = pads.Count;
            foreach (var uid in _palletMap.GetAnchoredEntities(grid, mapGrid, next))
            {
                if (pallets.TryComp(uid, out var pallet) && (pallet.PalletType & BuySellType.Sell) != 0 &&
                    !TerminatingOrDeleted(uid))
                    pads.Add(uid);
            }

            if (pads.Count != count)
                pending.Enqueue(next);
        }
    }
    // LuaM-end

    private void InitializeShuttle()
    {
        // LuaM-start
        SubscribeLocalEvent<CargoPalletComponent, ComponentStartup>((_, _, _) => _saleRevision++);
        SubscribeLocalEvent<CargoPalletComponent, ComponentShutdown>((_, _, _) => _saleRevision++);
        SubscribeLocalEvent<CargoPalletComponent, AnchorStateChangedEvent>(PalletChanged<AnchorStateChangedEvent>);
        SubscribeLocalEvent<CargoPalletComponent, ReAnchorEvent>(PalletChanged<ReAnchorEvent>);
        SubscribeLocalEvent<CargoPalletComponent, MoveEvent>(OnPalletMove);
        // LuaM-end
        SubscribeLocalEvent<TradeStationComponent, GridSplitEvent>(OnTradeSplit);

        SubscribeLocalEvent<CargoShuttleConsoleComponent, ComponentStartup>(OnCargoShuttleConsoleStartup);

        SubscribeLocalEvent<CargoPalletConsoleComponent, CargoPalletSellMessage>(OnPalletSale);
        SubscribeLocalEvent<CargoPalletConsoleComponent, CargoPalletAppraiseMessage>(OnPalletAppraise);
        SubscribeLocalEvent<CargoPalletConsoleComponent, BoundUIOpenedEvent>(OnPalletUIOpen);

        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestart);
    }

    #region Console

    private void UpdateCargoShuttleConsoles(EntityUid shuttleUid, CargoShuttleComponent _)
    {
        // Update pilot consoles that are already open.
        _console.RefreshDroneConsoles();

        // Update order consoles.
        var shuttleConsoleQuery = AllEntityQuery<CargoShuttleConsoleComponent>();

        while (shuttleConsoleQuery.MoveNext(out var uid, out var _))
        {
            var stationUid = _station.GetOwningStation(uid);
            if (stationUid != shuttleUid)
                continue;

            UpdateShuttleState(uid, stationUid);
        }
    }

    private void UpdatePalletConsoleInterface(Entity<CargoPalletConsoleComponent> uid) // Frontier: EntityUid<Entity
    {
        if (Transform(uid).GridUid is not { Valid: true } gridUid)
        {
            _uiSystem.SetUiState(uid.Owner,
                CargoPalletConsoleUiKey.Sale, // Frontier: uid<uid.Owner
                new CargoPalletConsoleInterfaceState(0, 0, false));
            return;
        }

        // Frontier: per-object market modification
        var contraband = new ContrabandSale(EntityManager); // LuaM
        GetPalletGoods(uid, gridUid, contraband, out var toSell, out var amount, out var noModAmount, out var blackMarketTaxAmount, out var frontierTaxAmount, out var nfsdTaxAmount, out var medicalTaxAmount, out _, out _);

        amount += noModAmount;
        // End Frontier

        // Monolith: display multiplier
        var station = _station.GetOwningStation(uid);
        var tradeCrateMultiplier = 1D;
        var otherMultiplier = 1D;

        if (TryComp<TradeCrateWildcardDestinationComponent>(station, out var wildcard))
            tradeCrateMultiplier = wildcard.ValueMultiplier;

        if (TryComp<MarketModifierComponent>(uid, out var marketModifier) && !marketModifier.Buy)
            otherMultiplier = marketModifier.Mod;

        _uiSystem.SetUiState(uid.Owner,
            CargoPalletConsoleUiKey.Sale, // Frontier: uid<uid.Owner
            new CargoPalletConsoleInterfaceState((int)amount, toSell.Count, true, tradeCrateMultiplier, otherMultiplier) { HasContraband = contraband.Total > 0 }); // LuaM
        // End Monolith
    }

    private void OnPalletUIOpen(EntityUid uid, CargoPalletConsoleComponent component, BoundUIOpenedEvent args)
    {
        UpdatePalletConsoleInterface((uid, component)); // Frontier: EntityUid<Entity
    }

    /// <summary>
    /// Ok so this is just the same thing as opening the UI, its a refresh button.
    /// I know this would probably feel better if it were like predicted and dynamic as pallet contents change
    /// However.
    /// I dont want it to explode if cargo uses a conveyor to move 8000 pineapple slices or whatever, they are
    /// known for their entity spam i wouldnt put it past them
    /// </summary>

    private void OnPalletAppraise(EntityUid uid, CargoPalletConsoleComponent component, CargoPalletAppraiseMessage args)
    {
        UpdatePalletConsoleInterface((uid, component)); // Frontier: EntityUid<Entity
    }

    private void OnCargoShuttleConsoleStartup(EntityUid uid, CargoShuttleConsoleComponent component, ComponentStartup args)
    {
        var station = _station.GetOwningStation(uid);
        UpdateShuttleState(uid, station);
    }

    private void UpdateShuttleState(EntityUid uid, EntityUid? station = null)
    {
        TryComp<StationCargoOrderDatabaseComponent>(station, out var orderDatabase);
        TryComp<CargoShuttleComponent>(orderDatabase?.Shuttle, out var shuttle);

        var orders = GetProjectedOrders(uid, station ?? EntityUid.Invalid, orderDatabase, shuttle);
        var shuttleName = orderDatabase?.Shuttle != null ? MetaData(orderDatabase.Shuttle.Value).EntityName : string.Empty;

        if (_uiSystem.HasUi(uid, CargoConsoleUiKey.Shuttle))
            _uiSystem.SetUiState(uid, CargoConsoleUiKey.Shuttle, new CargoShuttleConsoleBoundUserInterfaceState(
                station != null ? MetaData(station.Value).EntityName : Loc.GetString("cargo-shuttle-console-station-unknown"),
                string.IsNullOrEmpty(shuttleName) ? Loc.GetString("cargo-shuttle-console-shuttle-not-found") : shuttleName,
                orders
            ));
    }

    #endregion

    private void OnTradeSplit(EntityUid uid, TradeStationComponent component, ref GridSplitEvent args)
    {
        // If the trade station gets bombed it's still a trade station.
        foreach (var gridUid in args.NewGrids)
        {
            EnsureComp<TradeStationComponent>(gridUid);
        }
    }

    #region Shuttle

    /// <summary>
    /// Returns the orders that can fit on the cargo shuttle.
    /// </summary>
    private List<CargoOrderData> GetProjectedOrders(
        EntityUid consoleUid,
        EntityUid shuttleUid,
        StationCargoOrderDatabaseComponent? component = null,
        CargoShuttleComponent? shuttle = null)
    {
        var orders = new List<CargoOrderData>();

        if (component == null || shuttle == null || component.Orders.Count == 0)
            return orders;

        var spaceRemaining = GetCargoSpace(consoleUid, shuttleUid);
        for (var i = 0; i < component.Orders.Count && spaceRemaining > 0; i++)
        {
            var order = component.Orders[i];
            if (order.Approved)
            {
                var numToShip = order.OrderQuantity - order.NumDispatched;
                if (numToShip > spaceRemaining)
                {
                    // We won't be able to fit the whole order on, so make one
                    // which represents the space we do have left:
                    var reducedOrder = new CargoOrderData(order.OrderId,
                            order.ProductId, order.ProductName, order.Price, spaceRemaining, order.Requester, order.Reason, null);
                    orders.Add(reducedOrder);
                }
                else
                {
                    orders.Add(order);
                }
                spaceRemaining -= numToShip;
            }
        }

        return orders;
    }

    /// <summary>
    /// Get the amount of space the cargo shuttle can fit for orders.
    /// </summary>
    private int GetCargoSpace(EntityUid consoleUid, EntityUid gridUid)
    {
        var space = GetCargoPallets(consoleUid, gridUid, BuySellType.Buy).Count;
        return space;
    }

    /// <summary>
    /// Frontier addition - calculates distance between two EntityCoordinates
    /// Used to check for cargo pallets around the console instead of on the grid.
    /// </summary>
    /// <param name="point1">first point to get distance between</param>
    /// <param name="point2">second point to get distance between</param>
    /// <returns></returns>
    public static double CalculateDistance(EntityCoordinates point1, EntityCoordinates point2)
    {
        var xDifference = point2.X - point1.X;
        var yDifference = point2.Y - point1.Y;

        return Math.Sqrt(xDifference * xDifference + yDifference * yDifference);
    }

    // LuaM: Only purchase deliveries use the radius search.
    /// GetCargoPallets(gridUid, BuySellType.Buy) to return only Buy pads
    private List<(EntityUid Entity, CargoPalletComponent Component, TransformComponent PalletXform)> GetCargoPallets(EntityUid consoleUid, EntityUid gridUid, BuySellType requestType = BuySellType.All)
    {
        _pads.Clear();

        var query = AllEntityQuery<CargoPalletComponent, TransformComponent>();

        while (query.MoveNext(out var uid, out var comp, out var compXform))
        {
            // Frontier addition - To support multiple cargo selling stations we add a distance check for the pallets.
            var distance = CalculateDistance(compXform.Coordinates, Transform(consoleUid).Coordinates);
            var maxPalletDistance = DefaultPalletDistance;

            // Get the mapped checking distance from the console
            if (TryComp<CargoPalletConsoleComponent>(consoleUid, out var cargoShuttleComponent))
            {
                maxPalletDistance = cargoShuttleComponent.PalletDistance;
            }

            var isTooFarAway = distance > maxPalletDistance;
            // End of Frontier addition

            if (compXform.ParentUid != gridUid ||
                !compXform.Anchored || isTooFarAway)
            {
                continue;
            }

            if ((requestType & comp.PalletType) == 0)
            {
                continue;
            }

            _pads.Add((uid, comp, compXform));

        }

        return _pads;
    }

    private List<(EntityUid Entity, CargoPalletComponent Component, TransformComponent Transform)>
        GetFreeCargoPallets(EntityUid gridUid,
            List<(EntityUid Entity, CargoPalletComponent Component, TransformComponent Transform)> pallets)
    {
        _setEnts.Clear();

        List<(EntityUid Entity, CargoPalletComponent Component, TransformComponent Transform)> outList = new();

        foreach (var pallet in pallets)
        {
            var aabb = _lookup.GetAABBNoContainer(pallet.Entity, pallet.Transform.LocalPosition, pallet.Transform.LocalRotation);

            if (_lookup.AnyLocalEntitiesIntersecting(gridUid, aabb, LookupFlags.Dynamic))
                continue;

            outList.Add(pallet);
        }

        return outList;
    }

    #endregion

    #region Station

    private bool SellPallets(Entity<CargoPalletConsoleComponent> consoleUid, EntityUid gridUid, out double amount, out double noMultiplierAmount, out double blackMarketTaxAmount, out double frontierTaxAmount, out double nfsdTaxAmount, out double medicalTaxAmount, out Dictionary<string, FixedPoint2>? currencyInjections, out ProtoId<CompanyPrototype>? injectionCompany) // Frontier: first arg to Entity, add noMultiplierAmount
    {
        var contraband = new ContrabandSale(EntityManager); // LuaM
        GetPalletGoods(consoleUid, gridUid, contraband, out var toSell, out amount, out noMultiplierAmount, out blackMarketTaxAmount, out frontierTaxAmount, out nfsdTaxAmount, out medicalTaxAmount, out currencyInjections, out injectionCompany); // Frontier: add noMultiplierAmount

        Log.Debug($"Cargo sold {toSell.Count} entities for {amount} (plus {noMultiplierAmount} without mods). (Taxes: Black Market: {blackMarketTaxAmount}, CO: {frontierTaxAmount}, TSFMC: {nfsdTaxAmount}, MD: {medicalTaxAmount})"); // Frontier: add section in parentheses

        if (toSell.Count == 0)
            return false;

        EntityManager.System<CrimeSystem>().Record(consoleUid.Owner, contraband); // LuaM
        var ev = new EntitySoldEvent(toSell, gridUid); // Frontier: add gridUid
        RaiseLocalEvent(ref ev);

        // Collect all container entities and their contained entities recursively
        var allEntsToDelete = new HashSet<EntityUid>(toSell);

        // Make sure we delete all contained entities as well
        foreach (var ent in toSell)
        {
            if (TryComp<ContainerManagerComponent>(ent, out var containerManager))
            {
                // Recursively gather all entities inside containers
                var containedEntities = new HashSet<EntityUid>();
                GatherContainedEntities(ent, containerManager, containedEntities);
                allEntsToDelete.UnionWith(containedEntities);
            }
        }

        foreach (var ent in allEntsToDelete)
        {
            Del(ent);
        }

        return true;
    }

    /// <summary>
    /// Recursively gathers all entities inside containers
    /// </summary>
    private void GatherContainedEntities(EntityUid uid, ContainerManagerComponent containerManager, HashSet<EntityUid> containedEntities)
    {
        foreach (var container in containerManager.Containers.Values)
        {
            foreach (var entity in container.ContainedEntities)
            {
                containedEntities.Add(entity);

                // Recursively check containers inside this entity
                if (TryComp<ContainerManagerComponent>(entity, out var nestedContainers))
                {
                    GatherContainedEntities(entity, nestedContainers, containedEntities);
                }
            }
        }
    }

    private void GetPalletGoods(Entity<CargoPalletConsoleComponent> consoleUid, EntityUid gridUid, ContrabandSale contraband, out HashSet<EntityUid> toSell, out double amount, out double noMultiplierAmount, out double blackMarketTaxAmount, out double frontierTaxAmount, out double nfsdTaxAmount, out double medicalTaxAmount, out Dictionary<string, FixedPoint2>? currencyInjections, out ProtoId<CompanyPrototype>? injectionCompany) // Frontier: first arg to Entity, add noMultiplierAmount // Mono: add currencyInjections
    {
        amount = 0;
        noMultiplierAmount = 0;
        blackMarketTaxAmount = 0;
        frontierTaxAmount = 0;
        nfsdTaxAmount = 0;
        medicalTaxAmount = 0;
        toSell = new HashSet<EntityUid>();
        currencyInjections = null;
        injectionCompany = null;

        foreach (var palletUid in GetSalePallets(consoleUid, gridUid)) // LuaM
        {
            // Containers should already get the sell price of their children so can skip those.
            _setEnts.Clear();

            _lookup.GetEntitiesIntersecting(palletUid, _setEnts,
                LookupFlags.Dynamic | LookupFlags.Sundries);

            foreach (var ent in _setEnts)
            {
                // Dont sell:
                // - anything already being sold
                // - anything anchored (e.g. light fixtures)
                // - anything blacklisted (e.g. players).
                if (toSell.Contains(ent) ||
                    _xformQuery.TryGetComponent(ent, out var xform) &&
                    (xform.Anchored || !CanSell(ent, xform)))
                {
                    continue;
                }

                // Frontier: whitelisted consoles
                if (_whitelist.IsWhitelistFail(consoleUid.Comp.Whitelist, ent))
                    continue;
                // End Frontier

                if (_blacklistQuery.HasComponent(ent))
                    continue;

                var station = _station.GetOwningStation(ent);
                double multiplier = 1;

                if (station != null
                    && !HasComp<TradeCrateWildcardDestinationComponent>(station)
                    && TryComp<MarketModifierComponent>(consoleUid, out var marketModifier)
                    && !HasComp<IgnoreMarketModifierComponent>(ent)
                    && !marketModifier.Buy
                    && !HasComp<TradeCrateComponent>(ent))
                {
                    multiplier = marketModifier.Mod;
                }

                if (station != null
                    && TryComp<TradeCrateWildcardDestinationComponent>(station, out var wildcard)
                    && HasComp<TradeCrateComponent>(ent))
                {
                    multiplier = wildcard.ValueMultiplier;
                }

                // LuaM-start: account for nested items during the existing appraisal traversal.
                contraband.Multiplier = HasComp<IgnoreMarketModifierComponent>(ent) ? 1 : multiplier;
                var price = _pricing.GetPriceWithVendingDiscount(ent, gridUid, priced: contraband.Priced);
                if (price == 0)
                    continue;
                toSell.Add(ent);
                // LuaM-end

                // Frontier: check for items that are immune to market modifiers
                if (HasComp<IgnoreMarketModifierComponent>(ent))
                    noMultiplierAmount += price;
                else
                    amount += price * multiplier;


                // End Frontier: check for items that are immune to market modifiers
                // Mono: ItemTaxs to budgets.
                if (TryComp<ItemTaxComponent>(ent, out var itemTax))
                {
                    foreach (var (account, taxCoeff) in itemTax.TaxAccounts)
                    {
                        switch (account)
                        {
                            case SectorBankAccount.BlackMarket:
                                blackMarketTaxAmount += price * taxCoeff;
                                break;
                            case SectorBankAccount.Frontier:
                                frontierTaxAmount += price * taxCoeff;
                                break;
                            case SectorBankAccount.Nfsd:
                                if (taxCoeff > 0) // LuaM: penalties are settled independently
                                    nfsdTaxAmount += price * taxCoeff;
                                break;
                            case SectorBankAccount.Medical:
                                medicalTaxAmount += price * taxCoeff;
                                break;
                            default:
                                break;
                        }
                    }
                }
                // Mono: Calculate if any factions need to receive currency
                if (TryComp<CurrencyInjectionOnSellComponent>(ent, out var injection))
                {
                    injectionCompany = injection.Company;
                    if (currencyInjections == null)
                        currencyInjections = injection.Amount;
                    else
                    {
                        foreach (var key in injection.Amount.Keys)
                        {
                            if (currencyInjections.Keys.Contains(key))
                                currencyInjections[key] += injection.Amount[key];
                            else
                                currencyInjections[key] = injection.Amount[key];
                        }
                    }
                }
                // End Mono
            }
        }
    }

    // LuaM-start
    public bool GetContractCargo(Entity<CargoPalletConsoleComponent> console, List<EntityUid> goods,
        IReadOnlySet<string>? singles = null)
    {
        if (console.Comp.CashType != "Credit" || console.Comp.Whitelist != null ||
            Transform(console).GridUid is not { } grid || !Transform(console).Anchored)
            return false;

        var seen = new HashSet<EntityUid>();
        var pads = GetSalePallets(console, grid);
        foreach (var pad in pads)
        {
            _setEnts.Clear();
            _lookup.GetEntitiesIntersecting(pad, _setEnts, LookupFlags.Dynamic | LookupFlags.Sundries);
            foreach (var item in _setEnts)
            {
                if (!seen.Add(item) || EntityManager.IsQueuedForDeletion(item) ||
                    (TryComp<StackComponent>(item, out var stack)
                        ? stack.Unlimited || stack.Count <= 0
                        : !HasComp<Content.Shared.Anomaly.Components.AnomalyCoreComponent>(item) &&
                          (MetaData(item).EntityPrototype is not { } proto ||
                           singles?.Contains(proto.ID) != true &&
                           !(singles?.Contains("Jug") == true && proto.Parents?.Contains("Jug") == true))) ||
                    (TryComp<ItemTaxComponent>(item, out var tax) &&
                     (!HasComp<Content.Shared.Weapons.Ranged.Components.GunComponent>(item) ||
                      tax.TaxAccounts.Count != 1 ||
                      !tax.TaxAccounts.TryGetValue(SectorBankAccount.Nfsd, out var share) || share <= 0)) ||
                    HasComp<CurrencyInjectionOnSellComponent>(item))
                    continue;

                var xform = Transform(item);
                var gun = HasComp<Content.Shared.Weapons.Ranged.Components.GunComponent>(item);
                if (xform.ParentUid == grid && !xform.Anchored &&
                    (gun || !HasContractContents(item, xform)) && CanSell(item, xform))
                    goods.Add(item);
            }
        }
        return pads.Count > 0;
    }

    private bool HasContractContents(EntityUid item, TransformComponent transform)
    {
        // Materials can have solution entities even when there are no stored items.
        List<EntityUid>? attached = null;
        var children = transform.ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (HasComp<Content.Shared.Chemistry.Components.SolutionComponent>(child))
                continue;
            if (TryComp<Content.Shared.Clothing.Components.ToggleableClothingComponent>(item, out var suit))
            {
                if (child == suit.ActionEntity || HasComp<Content.Shared.Actions.InstantActionComponent>(child))
                    continue;
                attached ??= EntityManager.System<Content.Shared.Clothing.EntitySystems.ToggleableClothingSystem>()
                    .GetAttachedClothingsList(item, suit);
                if (attached?.Contains(child) == true)
                    continue;
            }
            return true;
        }
        return false;
    }
    // LuaM-end

    private bool CanSell(EntityUid uid, TransformComponent xform)
    {
        // Frontier: Look for blacklisted items and stop the selling of the container.
        if (_blacklistQuery.HasComponent(uid))
            return false;

        // Frontier: allow selling dead mobs, Mono: and mecha
        if (_mobQuery.TryComp(uid, out var mob) && mob.CurrentState != MobState.Dead && !TryComp<MechComponent>(uid, out _))
            return false;
        // End Frontier

        var complete = IsBountyComplete(uid, out var bountyEntities);

        // Recursively check for mobs at any point.
        var children = xform.ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (complete && bountyEntities.Contains(child))
                continue;

            if (!CanSell(child, _xformQuery.GetComponent(child)))
                return false;
        }

        return true;
    }

    private void OnPalletSale(EntityUid uid, CargoPalletConsoleComponent component, CargoPalletSellMessage args)
    {
        var xform = Transform(uid);

        if (xform.GridUid is not { Valid: true } gridUid)
        {
            _uiSystem.SetUiState(uid, CargoPalletConsoleUiKey.Sale,
            new CargoPalletConsoleInterfaceState(0, 0, false));
            return;
        }

        if (!SellPallets((uid, component), gridUid, out var price, out var noMultiplierPrice, out var blackMarketTaxAmount, out var frontierTaxAmount, out var nfsdTaxAmount, out var medicalTaxAmount, out var currencyInjections, out var injectionCompany)) // Frontier: convert first arg to Entity, add noMultiplierPrice
            return;

        price += noMultiplierPrice;

        // End Frontier: market modifiers & immune objects
        // Mono Begin
        if (blackMarketTaxAmount > 0)
            _bank.TrySectorDeposit(SectorBankAccount.BlackMarket, (int)blackMarketTaxAmount, LedgerEntryType.BlackMarketSales);
        if (frontierTaxAmount > 0)
            _bank.TrySectorDeposit(SectorBankAccount.Frontier, (int)frontierTaxAmount, LedgerEntryType.ColonialOutpostSales);
        if (nfsdTaxAmount > 0)
            _bank.TrySectorDeposit(SectorBankAccount.Nfsd, (int)nfsdTaxAmount, LedgerEntryType.TSFMCSales);
        if (medicalTaxAmount > 0)
            _bank.TrySectorDeposit(SectorBankAccount.Medical, (int)medicalTaxAmount, LedgerEntryType.MedicalSales);
        if (blackMarketTaxAmount < 0)
        {
            blackMarketTaxAmount = -blackMarketTaxAmount;
            _bank.TrySectorWithdraw(SectorBankAccount.BlackMarket, (int)blackMarketTaxAmount, LedgerEntryType.BlackMarketPenalties);
        }
        if (frontierTaxAmount < 0)
        {
            frontierTaxAmount = -frontierTaxAmount;
            _bank.TrySectorWithdraw(SectorBankAccount.Frontier, (int)frontierTaxAmount, LedgerEntryType.ColonialOutpostPenalties);
        }

        if (medicalTaxAmount < 0)
        {
            medicalTaxAmount = -medicalTaxAmount;
            _bank.TrySectorWithdraw(SectorBankAccount.Medical, (int)medicalTaxAmount, LedgerEntryType.MedicalPenalties);
        }

        // Faction currency injections
        if (injectionCompany != null && currencyInjections != null)
            _currencyInjection.InjectCurrency(injectionCompany ?? "PDV", currencyInjections); // the "if null" case should never actually be used here, but my IDE apparently thinks an explicit check of "is this not null" isn't good enough
        // Mono End
        var stackPrototype = _protoMan.Index<StackPrototype>(component.CashType);
        _stack.Spawn((int)price, stackPrototype, xform.Coordinates);
        _audio.PlayPvs(ApproveSound, uid);
        UpdatePalletConsoleInterface((uid, component)); // Frontier: EntityUid<Entity
    }

    #endregion

    private void OnRoundRestart(RoundRestartCleanupEvent ev)
    {
        Reset();
        CleanupTradeCrateDestinations(); // Frontier
    }
}

/// <summary>
/// Event broadcast raised by-ref before it is sold and
/// deleted but after the price has been calculated.
/// </summary>
[ByRefEvent]
public readonly record struct EntitySoldEvent(HashSet<EntityUid> Sold, EntityUid Grid);
