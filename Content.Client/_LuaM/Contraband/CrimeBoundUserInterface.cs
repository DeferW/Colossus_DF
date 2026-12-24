using Content.Shared._LuaM.Contraband;
using JetBrains.Annotations;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;

namespace Content.Client._LuaM.Contraband;

[UsedImplicitly]
public sealed class CrimeBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    private readonly Label _level = new();
    private readonly ProgressBar _bar = new() { MaxValue = 100, MinHeight = 16 };
    private readonly Label _stats = new();
    private readonly Label _history = new();
    private readonly Label _hint = new();
    private readonly Button _declare = new() { Disabled = true, Text = Loc.GetString("crime-declare") };
    private readonly Button _confirm = new() { Text = Loc.GetString("crime-confirm") };
    private readonly BoxContainer _choice = new() { Visible = false };

    protected override void Open()
    {
        base.Open();
        var window = this.CreateWindow<DefaultWindow>();
        window.Title = Loc.GetString("crime-title");
        var box = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 9, MinWidth = 500 };
        window.Contents.AddChild(box);
        box.AddChild(_level);
        box.AddChild(_bar);
        box.AddChild(_stats);
        box.AddChild(new Label { Text = Loc.GetString("crime-history"), FontColorOverride = Color.LightBlue });
        var scroll = new ScrollContainer { MinHeight = 180, MaxHeight = 180 };
        scroll.AddChild(_history);
        box.AddChild(scroll);
        box.AddChild(_hint);
        box.AddChild(_declare);
        box.AddChild(_choice);
        _choice.AddChild(_confirm);
        var cancel = new Button { Text = Loc.GetString("crime-cancel") };
        _choice.AddChild(cancel);
        _declare.OnPressed += _ => Confirm(true);
        cancel.OnPressed += _ => Confirm(false);
        _confirm.OnPressed += _ =>
        {
            Confirm(false);
            SendMessage(new DeclareRogerWar());
        };
    }

    private void Confirm(bool show)
    {
        _choice.Visible = show;
        _declare.Visible = !show;
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is not CrimeState data)
            return;

        var color = data.Percent switch
        {
            < 25 => "#69D99A",
            < 50 => "#F6D665",
            < 75 => "#FF9944",
            < 100 => "#FF6868",
            _ => "#FF304B",
        };
        _level.FontColorOverride = Color.FromHex(color);
        _bar.Modulate = Color.FromHex(color);
        _bar.Value = data.Percent;
        _level.Text = Loc.GetString("crime-level", ("percent", data.Percent),
            ("level", Loc.GetString($"crime-level-{data.Percent / 25}")));
        _stats.Text = Loc.GetString("crime-stats", ("total", data.Turnover.ToString("N0")),
            ("civil", data.Civil.ToString("N0")), ("military", data.Military.ToString("N0")), ("sales", data.Sales));
        _history.Text = data.History.Length == 0 ? Loc.GetString("crime-empty") : data.History;
        _hint.Text = data.Declared ? Loc.GetString("crime-declared") :
            data.Percent < 100 ? Loc.GetString("crime-requirements") :
            data.Minutes > 0 ? Loc.GetString("crime-wait", ("minutes", data.Minutes)) : Loc.GetString("crime-command-only");
        _declare.Disabled = data.Declared || data.Percent < 100 || data.Minutes > 0;
        if (_declare.Disabled)
            Confirm(false);
    }
}
