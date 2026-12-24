using System.Linq;
using Content.Client._LuaM.Trade; // LuaM
using Content.Shared._LuaM.Trade; // LuaM
using Robust.Client.UserInterface.Controls; // LuaM
using Content.Client.UserInterface.Fragments;
using Content.Shared._NF.BountyContracts;
using Content.Shared.CartridgeLoader;
using JetBrains.Annotations;
using Robust.Client.UserInterface;
using Robust.Shared.Prototypes;

namespace Content.Client._NF.BountyContracts.UI;

[UsedImplicitly]
public sealed partial class BountyContractUi : UIFragment
{
    private BountyContractUiFragment? _fragment;
    private BoundUserInterface? _userInterface;
    private TradeBoard? _market; // LuaM
    private ProtoId<BountyContractCollectionPrototype>? _lastCollection; // LuaM
    private BoundUserInterfaceState? _lastState = null;

    public override Control GetUIFragmentRoot()
    {
        return _fragment!;
    }

    public override void Setup(BoundUserInterface userInterface, EntityUid? fragmentOwner)
    {
        // LuaM-start
        if (_fragment is { Disposed: false } && _userInterface == userInterface)
            return;
        _fragment = new BountyContractUiFragment { Orientation = BoxContainer.LayoutOrientation.Vertical };
        _market = null;
        // LuaM-end
        _userInterface = userInterface;
        _lastState = null;
        _lastCollection = null; // LuaM
    }


    public override void UpdateState(BoundUserInterfaceState state)
    {
        if (_fragment == null)
            return;

        // LuaM-start
        if (state is TradeState market)
        {
            if (_market == null)
            {
                UnloadPreviousState();
                _market = new TradeBoard(SendMessage, () => SendMessage(new TradeRequest(TradeAction.Exit)));
                _fragment.AddChild(_market);
            }
            _market.Apply(market);
        }
        else if (state is BountyContractListUiState listState) // LuaM-end
            ShowListState(listState);
        else if (state is BountyContractCreateUiState createState)
            ShowCreateState(createState);
        _lastState = state;
    }

    private void UnloadPreviousState()
    {
        _market = null; // LuaM
        _fragment?.RemoveAllChildren();
    }

    private void ShowCreateState(BountyContractCreateUiState state)
    {
        _lastCollection = state.Collection; // LuaM

        // If the previous state is already a create state, do not destroy our old state.
        if (_lastState is BountyContractCreateUiState)
            return;

        UnloadPreviousState();

        var create = new BountyContractUiFragmentCreate(state.Collection);
        create.OnCancelPressed += OnCancelCreatePressed;
        create.OnCreatePressed += OnTryCreatePressed;

        create.SetPossibleTargets(state.Targets);
        create.SetVessels(state.Vessels);

        _fragment?.AddChild(create);
    }

    private void ShowListState(BountyContractListUiState state)
    {
        UnloadPreviousState();
        var tabs = new BountyContractUiFragmentTabSet();
        tabs.OnSelectCollection += OnSelectCollection;
        state.Collections.Reverse(); // invert order, show latest first
        foreach (var collection in state.Collections)
        {
            int newTabIndex = tabs.Children.Count();
            if (collection == state.Collection)
            {
                var list = new BountyContractUiFragmentList();
                list.OnCreateButtonPressed += OnOpenCreateUiPressed;
                list.OnRefreshButtonPressed += OnRefreshListPressed;
                list.OnRemoveButtonPressed += OnRemovePressed;
                list.OnToggleNotificationPressed += OnToggleNotificationPressed;
                list.SetContracts(state.Contracts, state.IsAllowedRemoveBounties, state.AuthorUid);
                list.SetCanCreate(state.IsAllowedCreateBounties);
                list.SetNotificationsEnabled(state.NotificationsEnabled);
                tabs.Children.Add(list);

                tabs.CurrentTab = newTabIndex;
                tabs.SetTabCollection(newTabIndex, collection);
            }
            else
            {
                var placeholder = new BountyContractUiFragmentListPlaceholder();
                tabs.Children.Add(placeholder);
                tabs.SetTabCollection(newTabIndex, collection);
            }
        }

        // LuaM-start
        var market = new Button { Text = Loc.GetString("trade-open") };
        market.OnPressed += _ => SendMessage(new TradeRequest(TradeAction.Browse));
        _fragment?.AddChild(market);
        tabs.VerticalExpand = true;
        // LuaM-end
        _fragment?.AddChild(tabs);
        _lastCollection = state.Collection;
    }

    // UI event handlers
    private void OnRemovePressed(BountyContract obj)
    {
        SendMessage(new BountyContractTryRemoveMessageEvent(obj.ContractId));
    }

    private void OnSelectCollection(ProtoId<BountyContractCollectionPrototype> collection)
    {
        SendMessage(MakeCommand(BountyContractCommand.RefreshList, collection));
    }

    private void OnRefreshListPressed()
    {
        SendCommand(BountyContractCommand.RefreshList); // LuaM
    }

    private void OnOpenCreateUiPressed()
    {
        SendCommand(BountyContractCommand.OpenCreateUi); // LuaM
    }

    private void OnCancelCreatePressed()
    {
        SendCommand(BountyContractCommand.CloseCreateUi); // LuaM
    }

    private void OnToggleNotificationPressed()
    {
        SendCommand(BountyContractCommand.ToggleNotifications); // LuaM
    }

    private void OnTryCreatePressed(BountyContractRequest contract)
    {
        SendMessage(new BountyContractTryCreateMessageEvent(contract));
    }

    // Convenience functions for message creation
    private BountyContractCommandMessageEvent MakeCommand(BountyContractCommand command, ProtoId<BountyContractCollectionPrototype> collection)
    {
        return new BountyContractCommandMessageEvent(command, collection);
    }

    // LuaM-start
    private void SendCommand(BountyContractCommand command)
    {
        if (_lastCollection is { } collection)
            SendMessage(MakeCommand(command, collection));
    }
    // LuaM-end

    private void SendMessage(CartridgeMessageEvent msg)
    {
        _userInterface?.SendMessage(new CartridgeUiMessage(msg));
    }
}
