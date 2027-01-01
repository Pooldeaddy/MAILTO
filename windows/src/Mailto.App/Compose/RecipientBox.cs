using Mailto.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Mailto.App.Compose;

/// <summary>Destinatarios como fichas, con sugerencias de los contactos conocidos.</summary>
internal sealed partial class RecipientBox : Grid
{
    private readonly WrapPanel _panel = new();
    private readonly AutoSuggestBox _box = new() { MinWidth = 160, BorderThickness = new(0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Func<string, List<Contact>> _find;
    public List<MailAddress> Items { get; }
    public event Action? Changed;

    private sealed record Choice(MailAddress Address) { public override string ToString() => Address.Full; }

    public RecipientBox(string label, List<MailAddress> items, Func<string, List<Contact>> find)
    {
        (Items, _find) = ([.. items], find);
        AutomationProperties.SetName(_box, label);
        _panel.Children.Add(_box);
        Children.Add(_panel);
        _box.TextChanged += (_, e) =>
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            var t = _box.Text;
            // Al escribir una coma o pegar una lista, lo completo pasa a fichas.
            if (t.IndexOfAny([',', ';', '\n']) >= 0) { Commit(); FocusBox(); return; }
            _box.ItemsSource = t.Trim().Length < 1 ? null : _find(t.Trim()).Where(c => Items.All(i => !i.Email.Equals(c.Email, StringComparison.OrdinalIgnoreCase))).Select(c => new Choice(c.Address)).ToList();
        };
        _box.QuerySubmitted += (_, e) => { if (e.ChosenSuggestion is Choice c) { _box.Text = ""; Add([c.Address]); } else Commit(); FocusBox(); };
        _box.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!_box.IsSuggestionListOpen) Commit(); });
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Back || _box.Text.Length > 0 || Items.Count == 0) return;
            Items.RemoveAt(Items.Count - 1);
            Paint(); Changed?.Invoke();
            e.Handled = true;
        };
        Paint();
    }

    public void FocusBox() => _box.Focus(FocusState.Programmatic);

    /// <summary>Convierte en fichas lo que quede escrito.</summary>
    public void Commit()
    {
        var t = _box.Text.Trim();
        if (t.Length == 0) return;
        _box.Text = "";
        _box.ItemsSource = null;
        var parsed = ComposeFactory.ParseAddresses(t);
        // Lo que no se entiende se queda a la vista, en rojo, en lugar de desaparecer.
        Add(parsed.Count > 0 ? parsed : [new MailAddress(t)]);
    }

    private void Add(IEnumerable<MailAddress> list)
    {
        foreach (var a in list) if (Items.All(i => !i.Email.Equals(a.Email, StringComparison.OrdinalIgnoreCase))) Items.Add(a);
        Paint();
        Changed?.Invoke();
    }

    private void Paint()
    {
        // La casilla no se saca nunca del panel: perdería el foco y lo siguiente que se teclee iría a otro sitio.
        while (_panel.Children.Count > 1) _panel.Children.RemoveAt(0);
        foreach (var a in Items)
        {
            var ok = ComposeFactory.IsValidAddress(a.Email);
            var chip = new Button { Padding = new(10, 3, 8, 4), CornerRadius = new(12), Content = Ui.Row(6, Ui.Text(a.Display, 13), Ui.Icon(Glyph.Cancel, 9)) }.Tip(ok ? $"{a.Full}. Pulsa para quitar" : $"«{a.Email}» no es una dirección válida. Pulsa para quitar");
            if (!ok) chip.BorderBrush = Ui.Brush("#D13438");
            chip.Click += (_, _) => { Items.Remove(a); Paint(); FocusBox(); Changed?.Invoke(); };
            _panel.Children.Insert(_panel.Children.Count - 1, chip);
        }
    }
}
