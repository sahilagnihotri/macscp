namespace MacSCP.App.Models;

public sealed partial class MainModel
{
    /// <summary>Whether <see cref="ConfirmLeaving(IEnumerable{MainModel}, IDialogs, string)"/> would ask something.</summary>
    internal static bool MustAsk(IEnumerable<MainModel> sessions) => sessions.Any(s => s.Transfers.IsUnfinished || s.Edits.Rows.Count > 0 || s.IsCopyingOut);
}
