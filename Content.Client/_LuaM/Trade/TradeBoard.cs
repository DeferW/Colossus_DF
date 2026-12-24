/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using Content.Client.UserInterface.Controls;
using Robust.Client.Graphics;
using Content.Shared._LuaM.Trade;
using Content.Shared._LuaM.Yupi;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._LuaM.Trade;

public sealed partial class TradeBoard : BoxContainer
{
    [Dependency] private IGameTiming _time = default!;
    private readonly Action<TradeRequest> _send;
    private readonly BoxContainer _header = new();
    private readonly BoxContainer _body = new() { Orientation = LayoutOrientation.Vertical, HorizontalExpand = true };
    private readonly LineEdit _search = new() { HorizontalExpand = true };
    private readonly OptionButton _category = new();
    private readonly Button _mine = new() { ToggleMode = true };
    private readonly BoxContainer _filters = new() { Orientation = LayoutOrientation.Vertical };
    private readonly RichTextLabel _status = new();
    private TradeState? _state;
    private TradeOffer? _draft;
    private int _editing;
    private TimeSpan _nextUpdate;
    private bool _browsing;
    private readonly Dictionary<int, (TradePost Post, Control Panel, RichTextLabel Header)> _rows = new();
    private readonly List<int> _removed = new();
    private string? _viewer;
    private static readonly Color Gold = Color.FromHex("#E8C25A");

    public TradeBoard(Action<TradeRequest> send, Action back)
    {
        IoCManager.InjectDependencies(this);
        _send = send;
        Orientation = LayoutOrientation.Vertical;
        HorizontalExpand = VerticalExpand = true;
        Margin = new Thickness(4);
        AddChild(_header);
        ActionButton(_header, "trade-back", back);
        ActionButton(_header, "trade-add", () => Edit(null));
        ActionButton(_header, "trade-refresh", () => _send(new TradeRequest(TradeAction.Browse)));
        AddChild(_status);
        AddChild(_filters);
        _category.AddItem(Loc.GetString("trade-all"));
        Categories(_category);
        _category.Select(0);
        _category.OnItemSelected += args =>
        {
            _category.Select(args.Id);
            Browse();
        };
        var selectors = new BoxContainer();
        _category.HorizontalExpand = true;
        selectors.AddChild(_category);
        _search.PlaceHolder = Loc.GetString("trade-search");
        _search.OnTextChanged += _ => Browse();
        _filters.AddChild(_search);
        _mine.Text = Loc.GetString("trade-mine");
        _mine.OnToggled += _ => Browse();
        selectors.AddChild(_mine);
        _filters.AddChild(selectors);
        var scroll = new ScrollContainer { VerticalExpand = true, HScrollEnabled = false };
        scroll.AddChild(_body);
        AddChild(scroll);
    }

    private static string Category(TradeCategory category) => Loc.GetString("trade-cat-" + category.ToString().ToLowerInvariant());

    private static void Categories(OptionButton button)
    {
        foreach (var category in Enum.GetValues<TradeCategory>())
            button.AddItem(Category(category));
    }

    private static Button ActionButton(Control parent, string key, Action action)
    {
        var button = new Button { Text = Loc.GetString(key), HorizontalExpand = true };
        button.OnPressed += _ => action();
        parent.AddChild(button);
        return button;
    }

    private static void TextLine(Control parent, string text, Color? color = null)
    {
        var label = new RichTextLabel { HorizontalExpand = true };
        label.SetMessage(FormattedMessage.FromUnformatted(text), color ?? Color.White);
        parent.AddChild(label);
    }

    private static LineEdit Field(Control parent, string key, string value, int max)
    {
        TextLine(parent, Loc.GetString(key), Color.LightGray);
        var input = new LineEdit { Text = value, HorizontalExpand = true, IsValid = s => s.Length <= max };
        parent.AddChild(input);
        return input;
    }

    public void Apply(TradeState state)
    {
        if (_state?.Code != state.Code)
            _draft = null;
        _state = state;
        _status.SetMessage(FormattedMessage.FromUnformatted(state.Status), state.Rejected ? Color.Salmon : Gold);
        if (state.Rejected && _draft != null && (_editing == 0 || state.Posts.Exists(post => post.Id == _editing)))
        {
            Edit(_editing == 0 ? null : state.Posts.Find(p => p.Id == _editing), _draft);
            return;
        }
        Browse();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (!_browsing || _time.CurTime < _nextUpdate)
            return;

        _nextUpdate = TimeSpan.MaxValue;
        foreach (var (post, panel, header) in _rows.Values)
        {
            if (post.Expires <= _time.CurTime)
            {
                _body.RemoveChild(panel);
                _removed.Add(post.Id);
                continue;
            }
            UpdateTime(post, header);
        }
        foreach (var id in _removed)
            _rows.Remove(id);
        _removed.Clear();
        if (_body.ChildCount == 0)
            TextLine(_body, Loc.GetString("trade-empty"), Color.LightGray);
    }

    private void UpdateTime(TradePost post, RichTextLabel header)
    {
        var minutes = (int)Math.Ceiling((post.Expires - _time.CurTime).TotalMinutes);
        var next = post.Expires - TimeSpan.FromMinutes(minutes - 1);
        if (next < _nextUpdate)
            _nextUpdate = next;
        header.SetMessage(FormattedMessage.FromUnformatted(Loc.GetString("trade-head",
            ("category", Category(post.Offer.Category)), ("minutes", minutes))), Accent(post.Offer.Category));
    }

    private void Browse()
    {
        if (_state == null)
            return;
        _draft = null;
        if (!_browsing || _viewer != _state.Code || _rows.Count == 0)
        {
            _viewer = _state.Code;
            _body.RemoveAllChildren();
            _rows.Clear();
        }
        _browsing = _filters.Visible = true;
        _header.Visible = true;
        var visible = new HashSet<int>();
        var added = new List<(Control Panel, int Position)>();
        _nextUpdate = TimeSpan.MaxValue;
        foreach (var post in _state.Posts)
        {
            var mine = post.Code == _state.Code;
            var offer = post.Offer;
            if (post.Expires <= _time.CurTime || _mine.Pressed && !mine ||
                _category.SelectedId > 0 && _category.SelectedId != (int)offer.Category + 1)
                continue;
            var content = $"{offer.Title} {offer.Details} {post.Author} {offer.Place} {offer.Contact} {post.Code}";
            if (!content.Contains(_search.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            // The server issues a new post ID on every edit.
            visible.Add(post.Id);
            if (_rows.TryGetValue(post.Id, out var existing))
            {
                UpdateTime(post, existing.Header);
                continue;
            }

            var box = Card(offer);
            var header = new RichTextLabel { HorizontalExpand = true };
            box.AddChild(header);
            _rows.Add(post.Id, (post, box.Parent!, header));
            added.Add((box.Parent!, visible.Count - 1));
            UpdateTime(post, header);
            TextLine(box, offer.Title);
            TextLine(box, post.Author, Color.FromHex("#A6B7C8"));
            var row = new BoxContainer { Margin = new Thickness(0, 4, 0, 0) };
            box.AddChild(row);
            var amount = new Label { Text = Cost(offer), FontColorOverride = Gold, HorizontalExpand = true };
            row.AddChild(amount);
            ActionButton(row, "trade-view", () => Details(post, mine)).HorizontalExpand = false;
        }
        foreach (var (id, row) in _rows)
        {
            if (visible.Contains(id))
                continue;
            _body.RemoveChild(row.Panel);
            _removed.Add(id);
        }
        foreach (var id in _removed)
            _rows.Remove(id);
        _removed.Clear();
        foreach (var (panel, position) in added)
            panel.SetPositionInParent(position);
        if (_body.ChildCount == 0)
            TextLine(_body, Loc.GetString("trade-empty"), Color.LightGray);
    }

    private static Color Accent(TradeCategory category) => Color.FromHex(category switch
    {
        TradeCategory.Request => "#F79885",
        TradeCategory.Service => "#B6A2FA",
        TradeCategory.Crew => "#79D7F3",
        TradeCategory.Freight => "#EDBF79",
        TradeCategory.Buy => "#91B9FF",
        _ => "#76D6AF",
    });

    private static string Cost(TradeOffer offer) => offer.Total == 0
        ? Loc.GetString("trade-negotiable")
        : Loc.GetString("yupi-ui-credits", ("amount", YupiRules.FormatCredits(offer.Total)));

    private BoxContainer Card(TradeOffer offer)
    {
        var panel = new PanelContainer
        {
            HorizontalExpand = true,
            Margin = new Thickness(0, 3),
            PanelOverride = new StyleBoxFlat
            {
                BackgroundColor = Color.FromHex("#18252F"),
                BorderColor = Accent(offer.Category),
                BorderThickness = new Thickness(3, 0, 0, 0),
            },
        };
        var body = new BoxContainer { Orientation = LayoutOrientation.Vertical, Margin = new Thickness(9, 6) };
        panel.AddChild(body);
        _body.AddChild(panel);
        return body;
    }

    private void Subpage()
    {
        _browsing = _header.Visible = _filters.Visible = false;
        _body.RemoveAllChildren();
        _status.SetMessage(FormattedMessage.FromUnformatted(string.Empty));
        ActionButton(_body, "trade-list", Browse);
    }

    private void Details(TradePost post, bool mine)
    {
        Subpage();
        var offer = post.Offer;
        var box = Card(offer);
        TextLine(box, Category(offer.Category), Accent(offer.Category));
        TextLine(box, offer.Title);
        TextLine(box, offer.Quantity > 1 && offer.Price != 0
            ? Loc.GetString("trade-cost", ("quantity", offer.Quantity),
                ("price", YupiRules.FormatCredits(offer.Price)), ("total", YupiRules.FormatCredits(offer.Total)))
            : Cost(offer), Gold);
        if (offer.Price == 0 && offer.Quantity > 1)
            TextLine(box, $"{Loc.GetString("trade-quantity")} · {offer.Quantity}");
        if (offer.Details.Length > 0)
            TextLine(box, offer.Details, Color.LightGray);
        var contact = Card(offer);
        TextLine(contact, Loc.GetString("trade-recipient", ("name", post.Author), ("code", post.Code)));
        if (offer.Place.Length > 0)
            TextLine(contact, Loc.GetString("trade-where", ("place", offer.Place)), Color.LightGray);
        TextLine(contact, Loc.GetString("trade-how", ("contact", offer.Contact)), Color.LightGray);
        if (mine)
        {
            ActionButton(_body, "trade-edit", () => Edit(post));
            var close = new ConfirmButton { Text = Loc.GetString("trade-close"), ConfirmationText = Loc.GetString("trade-sure") };
            close.OnPressed += _ => _send(new TradeRequest(TradeAction.Close, post.Id));
            _body.AddChild(close);
            return;
        }
        ActionButton(_body, "trade-copy", () => IoCManager.Resolve<IClipboardManager>().SetText(post.Code));
        if (offer.Category is not (TradeCategory.Buy or TradeCategory.Request or TradeCategory.Crew))
            ActionButton(_body, "trade-pay", () => Payment(post));
    }

    private void Edit(TradePost? post, TradeOffer? draft = null)
    {
        Subpage();
        if (draft != null && _state != null)
            TextLine(_body, _state.Status, Color.Salmon);
        _editing = post?.Id ?? 0;
        var offer = draft ?? post?.Offer;
        var category = new OptionButton();
        Categories(category);
        category.Select((int)(offer?.Category ?? TradeCategory.Sell));
        _body.AddChild(category);
        var title = Field(_body, "trade-title", offer?.Title ?? "", 48);
        var hint = new RichTextLabel { HorizontalExpand = true };
        _body.AddChild(hint);
        TextLine(_body, Loc.GetString("trade-details"), Color.LightGray);
        var details = new TextEdit { MinHeight = 100, HorizontalExpand = true, TextRope = new Rope.Leaf(offer?.Details ?? "") };
        _body.AddChild(details);
        var placeLabel = new Label();
        _body.AddChild(placeLabel);
        var place = new LineEdit { Text = offer?.Place ?? "", IsValid = value => value.Length <= 48 };
        _body.AddChild(place);
        var contact = Field(_body, "trade-contact", offer?.Contact ?? "", 48);
        var units = new BoxContainer { Orientation = LayoutOrientation.Vertical };
        _body.AddChild(units);
        var quantity = Field(units, "trade-quantity", offer?.Quantity.ToString() ?? "1", 7);
        var rate = new Label();
        _body.AddChild(rate);
        var price = new LineEdit { Text = offer?.Price.ToString() ?? "0", IsValid = value => value.Length <= 10 };
        _body.AddChild(price);
        void Select(int id)
        {
            category.Select(id);
            units.Visible = (TradeCategory)id is TradeCategory.Buy or TradeCategory.Sell;
            var example = (TradeCategory)id switch
            {
                TradeCategory.Request => "trade-example-request",
                TradeCategory.Service => "trade-example-service",
                TradeCategory.Crew => "trade-example-crew",
                TradeCategory.Freight => "trade-example-freight",
                _ => "trade-example-other",
            };
            hint.SetMessage(FormattedMessage.FromUnformatted(Loc.GetString(example)), Accent((TradeCategory)id));
            placeLabel.Text = Loc.GetString(units.Visible ? "trade-place" : "trade-location");
            rate.Text = Loc.GetString(units.Visible ? "trade-price" : "trade-budget");
        }
        category.OnItemSelected += args => Select(args.Id);
        Select(category.SelectedId);
        TextLine(_body, Loc.GetString("trade-terms"), Gold);
        ActionButton(_body, "trade-save", () =>
        {
            if (!int.TryParse(units.Visible ? quantity.Text : "1", out var count) || !int.TryParse(price.Text, out var cost))
            {
                _status.SetMessage(FormattedMessage.FromUnformatted(Loc.GetString("trade-invalid")), Color.Salmon);
                return;
            }
            if (details.TextLength > 400)
            {
                _status.SetMessage(FormattedMessage.FromUnformatted(Loc.GetString("trade-long")), Color.Salmon);
                return;
            }
            _draft = new TradeOffer((TradeCategory)category.SelectedId, title.Text.Trim(), Rope.Collapse(details.TextRope).Replace("\r", "").Trim(),
                place.Text.Trim(), contact.Text.Trim(), count, cost);
            _send(new TradeRequest(TradeAction.Save, _editing, _draft));
        });
        ActionButton(_body, "trade-cancel", Browse);
    }

    private void Payment(TradePost post)
    {
        if (_state == null)
            return;
        Subpage();
        TextLine(_body, post.Offer.Title, Gold);
        TextLine(_body, Loc.GetString("trade-recipient", ("name", post.Author), ("code", post.Code)));
        TextLine(_body, Loc.GetString("trade-balance", ("balance", YupiRules.FormatCredits(_state.Balance))));
        var input = Field(_body, "trade-amount", post.Offer.Total.ToString(), 10);
        input.Editable = post.Offer.Total == 0;
        var preview = new BoxContainer { Orientation = LayoutOrientation.Vertical };
        _body.AddChild(preview);
        void Review()
        {
            preview.RemoveAllChildren();
            if (!int.TryParse(input.Text, out var amount) || amount <= 0 || amount > _state.Balance)
            {
                TextLine(preview, Loc.GetString("trade-funds"), Color.Salmon);
                return;
            }
            var fee = (int)YupiRules.GetCommission(amount, _state.Allowance);
            TextLine(preview, Loc.GetString("yupi-ui-commission-preview", ("commission", YupiRules.FormatCredits(fee)),
                ("total", YupiRules.FormatCredits((long)amount + fee))));
            if ((long)amount + fee > _state.Balance)
            {
                TextLine(preview, Loc.GetString("yupi-error-insufficient-funds"), Color.Salmon);
                return;
            }
            TextLine(preview, Loc.GetString("trade-warning"), Gold);
            var confirm = new ConfirmButton { Text = Loc.GetString("trade-pay"), ConfirmationText = Loc.GetString("trade-confirm"),
                HorizontalExpand = true };
            confirm.OnPressed += _ =>
            {
                confirm.Disabled = true;
                _send(new TradeRequest(TradeAction.Pay, post.Id, amount: amount, fee: fee));
            };
            preview.AddChild(confirm);
        }
        input.OnTextChanged += _ => Review();
        Review();
    }
}
