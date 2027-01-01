using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml.Controls;

namespace Mailto.App.Settings;

/// <summary>Condiciones de una regla o de un buzón inteligente. Modifica la lista que recibe.</summary>
internal sealed partial class ConditionsEditor : StackPanel
{
    private readonly List<Condition> _list;
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly Action? _changed;

    public ConditionsEditor(List<Condition> list, bool matchAll, Action<bool> setMatchAll, Action? changed = null)
    {
        (_list, _changed) = (list, changed);
        Spacing = 8;
        Children.Add(Ui.Row(8, Ui.Text("Si se cumple"), Ui.Combo([true, false], matchAll, a => a ? "todo lo siguiente" : "algo de lo siguiente", v => { setMatchAll(v); changed?.Invoke(); })));
        Children.Add(_rows);
        Children.Add(Ui.Button("Añadir condición", () => { list.Add(new()); Paint(); changed?.Invoke(); }));
        Paint();
    }

    private void Paint()
    {
        _rows.Children.Clear();
        foreach (var c in _list)
        {
            var row = Ui.Row(6, Ui.Combo(Enum.GetValues<ConditionField>(), c.Field, f => f.Title(), f => { c.Field = f; Paint(); _changed?.Invoke(); }));
            if (c.Field.IsText()) { row.Children.Add(Ui.Combo(Enum.GetValues<ConditionOp>(), c.Op, o => o.Title(), o => { c.Op = o; _changed?.Invoke(); })); row.Children.Add(Ui.Input(c.Value, "Texto", v => { c.Value = v; _changed?.Invoke(); })); }
            else if (c.Field.IsNumber())
            {
                var n = new NumberBox { Value = double.TryParse(c.Value, out var v) ? v : 0, Minimum = 0, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinWidth = 100 }.Tip(c.Field.Title());
                n.ValueChanged += (_, e) => { c.Value = double.IsNaN(e.NewValue) ? "" : ((long)e.NewValue).ToString(); _changed?.Invoke(); };
                row.Children.Add(n);
            }
            else row.Children.Add(Ui.Combo([true, false], c.IsTrue, v => v ? "sí" : "no", v => { c.IsTrue = v; _changed?.Invoke(); }));
            var remove = Ui.IconButton(Glyph.Cancel, "Quitar condición", () => { _list.Remove(c); Paint(); _changed?.Invoke(); }, 11);
            remove.IsEnabled = _list.Count > 1;
            row.Children.Add(remove);
            _rows.Children.Add(row);
        }
    }
}

/// <summary>Servidor, puerto, seguridad y usuario.</summary>
internal sealed partial class ServerFields : StackPanel
{
    public ServerFields(string title, ServerConfig c, Action? changed = null)
    {
        Spacing = 6;
        var warn = Ui.Text("Tu contraseña viajará sin cifrar.", 12, wrap: true);
        warn.Foreground = Ui.Brush("#D13438");
        void Update() { warn.Visibility = c.Security == ConnectionSecurity.None ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed; changed?.Invoke(); }
        var port = new NumberBox { Value = c.Port, Minimum = 1, Maximum = 65535, Width = 90 }.Tip("Puerto");
        port.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) c.Port = (int)e.NewValue; Update(); };
        var security = Ui.Combo(Enum.GetValues<ConnectionSecurity>(), c.Security, s => s switch { ConnectionSecurity.Tls => "TLS", ConnectionSecurity.StartTLS => "STARTTLS", _ => "Sin cifrar" }, s => { c.Security = s; Update(); });
        security.MinWidth = 110;
        security.Tip("Seguridad de la conexión");
        Children.Add(Ui.Text(title, bold: true));
        Children.Add(Ui.Columns(6, (Ui.Star, Ui.Input(c.Host, "servidor", v => { c.Host = v; Update(); })), (Ui.Auto, port), (Ui.Auto, security)));
        Children.Add(Ui.Input(c.Username ?? "", "Usuario, si es distinto del correo", v => { c.Username = v.Length == 0 ? null : v; Update(); }));
        Children.Add(warn);
        warn.Visibility = c.Security == ConnectionSecurity.None ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }
}
