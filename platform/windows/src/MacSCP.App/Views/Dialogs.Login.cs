using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MacSCP.Core.Sftp;

namespace MacSCP.App.Views;

// Questions of a server during a login. Its texts stand in a frame of their own, because they can say anything.
public sealed partial class Dialogs
{
    public Task<IReadOnlyList<string>?> AnswerAsync(LoginQuestion question, CancellationToken ct) => OnUiAsync<IReadOnlyList<string>?>(ct, null, box =>
    {
        var texts = new StackPanel();
        var frame = new Border { BorderThickness = new(1), CornerRadius = new(4), Padding = new(12, 10, 12, 12), Margin = new(0, 14, 0, 0), MaxWidth = 420, Child = texts };
        frame.SetResourceReference(Border.BorderBrushProperty, "Line");
        AutomationProperties.SetAutomationId(frame, "FromServer");
        void Text(string text, FontWeight weight = default) => texts.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = weight == default ? FontWeights.Normal : weight, Margin = new(0, 0, 0, 6) });
        if (question.Title.Length > 0) Text(question.Title, FontWeights.SemiBold);
        if (question.Instruction.Length > 0) texts.Children.Add(new ScrollViewer { MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock { Text = question.Instruction, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) } });
        var fields = question.Prompts.Select((prompt, i) =>
        {
            Text(prompt.Text);
            Control field = prompt.IsSecret ? new PasswordBox() : new TextBox();
            field.Margin = new(0, 0, 0, i < question.Prompts.Count - 1 ? 12 : 0);
            AutomationProperties.SetAutomationId(field, "LoginAnswer" + i); AutomationProperties.SetName(field, prompt.Text);
            texts.Children.Add(field);
            return field;
        }).ToList();
        box.Body.Children.Add(frame);
        box.Say("What you type here is sent to this server and not saved.");
        box.Answer("Log in", () => box.DialogResult = true, isDefault: true);
        box.Answer("Cancel", null, isCancel: true);
        box.Loaded += (_, _) => fields.FirstOrDefault()?.Focus();
        return box.Ask() ? [.. fields.Select(f => f is PasswordBox p ? p.Password : ((TextBox)f).Text)] : null;
    }, "Log in", $"{question.Server} asks for more",
       question.IsRefused ? "It did not accept the last login. Try again."
       : question.IsFurther ? "It allows one session for each login, and that one is in use. Log in once more. If it asks for a code, wait for a new one."
       : question.IsRepeated ? "The connection was lost, so you have to log in again. A code that you used before does not work twice."
       : "It wants to know something besides your password or key.");
}
