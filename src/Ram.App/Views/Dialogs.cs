using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ram.Core;

namespace Ram.App.Views;

/// <summary>Small dialogs built in code: one text, one decision.</summary>
public abstract class SimpleDialog : Window
{
    protected StackPanel Body { get; } = new() { Margin = new Thickness(24, 20, 24, 20) };

    protected SimpleDialog(Window? owner, string title)
    {
        Style = (Style)Application.Current.FindResource("Ram.Window");
        Owner = owner is { IsVisible: true } ? owner : null;
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = Owner is null;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Content = Body;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    protected static TextBlock Text(string text, string style = "Ram.Text", double top = 0) =>
        new() { Text = text, Style = (Style)Application.Current.FindResource(style), Margin = new Thickness(0, top, 0, 0) };

    protected static Button Action(string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0), IsDefault = primary };
        if (primary) button.SetResourceReference(StyleProperty, "AccentButtonStyle");
        button.Click += (_, _) => action();
        return button;
    }

    protected void AddButtons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        foreach (var b in buttons) panel.Children.Add(b);
        Body.Children.Add(panel);
    }
}

public sealed class MessageDialog : SimpleDialog
{
    private bool _confirmed;

    private MessageDialog(Window? owner, string message, string hint, string? confirm) : base(owner, "Roblox Account Manager")
    {
        var heading = Text(message);
        heading.FontSize = 17;
        heading.FontWeight = FontWeights.SemiBold;
        Body.Children.Add(heading);
        Body.Children.Add(Text(hint, top: 8));
        if (confirm is null) AddButtons(Action(L.T("Close"), Close, primary: true));
        else AddButtons(Action(L.T("Cancel"), Close), Action(confirm, () => { _confirmed = true; Close(); }, primary: true));
    }

    public static void Show(Window? owner, string message, string hint) => new MessageDialog(owner, message, hint, null).ShowDialog();

    public static bool Confirm(Window? owner, string message, string hint, string confirm)
    {
        var dialog = new MessageDialog(owner, message, hint, confirm);
        dialog.ShowDialog();
        return dialog._confirmed;
    }
}

public sealed class PromptDialog : SimpleDialog
{
    private string? _result;

    private PromptDialog(Window owner, string title, string label, string value, string confirm) : base(owner, title)
    {
        var box = new TextBox { Text = value, MaxLength = 60 };
        Body.Children.Add(Text(label));
        box.Margin = new Thickness(0, 8, 0, 0);
        Body.Children.Add(box);
        AddButtons(Action(L.T("Cancel"), Close), Action(confirm, () =>
        {
            if (box.Text.Trim().Length == 0) return;
            _result = box.Text.Trim();
            Close();
        }, primary: true));
        Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
    }

    public static string? Ask(Window owner, string title, string label, string value, string confirm)
    {
        var dialog = new PromptDialog(owner, title, label, value, confirm);
        dialog.ShowDialog();
        return dialog._result;
    }
}

public enum AddAccountChoice { None, SignIn, Manual }

public sealed class AddAccountDialog : SimpleDialog
{
    private AddAccountChoice _choice;

    private AddAccountDialog(Window owner) : base(owner, L.T("Add account"))
    {
        Body.Children.Add(Text(L.T("Sign in on the official Roblox page. Or just save the credentials for now and sign in later.")));
        AddButtons(Action(L.T("Save only"), () => Choose(AddAccountChoice.Manual)), Action(L.T("Sign in to Roblox"), () => Choose(AddAccountChoice.SignIn), primary: true));
    }

    private void Choose(AddAccountChoice choice)
    {
        _choice = choice;
        Close();
    }

    public static AddAccountChoice Ask(Window owner)
    {
        var dialog = new AddAccountDialog(owner);
        dialog.ShowDialog();
        return dialog._choice;
    }
}

/// <summary>Asks for the master password at startup or after locking.</summary>
public sealed class UnlockWindow : SimpleDialog
{
    public UnlockWindow(IAccountStore store) : base(null, L.T("Unlock Roblox Account Manager"))
    {
        var box = new PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
        var error = Text("", top: 8);
        error.SetResourceReference(TextBlock.ForegroundProperty, "Ram.Danger");
        error.Visibility = Visibility.Collapsed;
        Body.Children.Add(Text(L.T("Master password")));
        Body.Children.Add(box);
        Body.Children.Add(error);
        Button unlock = null!;
        unlock = Action(L.T("Unlock"), async () =>
        {
            unlock.IsEnabled = false;
            try
            {
                if (await store.UnlockAsync(box.Password))
                {
                    DialogResult = true;
                    return;
                }
                error.Text = L.T("The password is wrong.");
            }
            catch (RamException e) { error.Text = $"{e.Message} {e.Hint}"; }
            error.Visibility = Visibility.Visible;
            unlock.IsEnabled = true;
            box.SelectAll();
            box.Focus();
        }, primary: true);
        AddButtons(Action(L.T("Exit"), Close), unlock);
        Loaded += (_, _) => box.Focus();
    }
}
