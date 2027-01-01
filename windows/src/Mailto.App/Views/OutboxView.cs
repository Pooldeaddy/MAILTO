using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mailto.App.Views;

/// <summary>Bandeja de salida: programados, en curso y fallidos.</summary>
internal sealed partial class OutboxView : Grid
{
    private readonly AppModel _m;
    private readonly StackPanel _list = new() { Spacing = 6, Padding = new(20, 14, 20, 20) };
    public OutboxView(AppModel m) { _m = m; Children.Add(new ScrollViewer { Content = _list }); Refresh(); }

    public void Refresh()
    {
        _list.Children.Clear();
        _list.Children.Add(Ui.Text("Bandeja de salida", 20, bold: true));
        if (_m.Outbox.Count == 0) { _list.Children.Add(Ui.Text("Aquí verás los envíos programados y los que hayan fallado. Para programar uno, usa «Programar» en la ventana del mensaje.", dim: true, wrap: true)); return; }
        _list.Children.Add(Ui.Text("Los envíos programados salen mientras Mailto está abierto, aunque sea minimizado. Si no lo está, saldrán al volver a abrirlo.", 12, dim: true, wrap: true));
        foreach (var i in _m.Outbox)
        {
            var state = i.State switch { OutboxState.Sending => "Enviando…", OutboxState.Failed => i.Error is { Length: > 0 } e ? e : "No se pudo enviar", _ => (i.Error is { Length: > 0 } w ? w + " · " : "") + "Saldrá el " + Formatting.LongDate(i.SendAt) };
            var buttons = Ui.Row(6);
            if (i.State != OutboxState.Sending)
            {
                buttons.Children.Add(Ui.Button(i.State == OutboxState.Failed ? "Reintentar" : "Enviar ahora", () => _m.Reschedule(i.Id, DateTimeOffset.Now)));
                buttons.Children.Add(new DropDownButton { Content = "Cambiar hora", Flyout = Menus.Lazy(() => Menus.Schedule(this, "Cambiar hora", d => _m.Reschedule(i.Id, d), i.SendAt)) });
                buttons.Children.Add(Ui.Button("Editar", () => _m.Reopen(i.Id)));
                buttons.Children.Add(Ui.IconButton(Glyph.Cancel, "Cancelar el envío y guardarlo en Borradores", () => _m.ReturnToDrafts(i.Id), 12));
            }
            buttons.VerticalAlignment = VerticalAlignment.Center;
            _list.Children.Add(Ui.Card(Ui.Columns(12, (Ui.Star, Ui.Column(2, Ui.Text(i.Draft.Subject.Length == 0 ? "(sin asunto)" : i.Draft.Subject, bold: true), Ui.Text("Para " + string.Join(", ", i.Draft.AllRecipients.Select(a => a.Display)), dim: true), Ui.Text(state, 12, dim: true, wrap: true))), (Ui.Auto, buttons))));
        }
    }
}
