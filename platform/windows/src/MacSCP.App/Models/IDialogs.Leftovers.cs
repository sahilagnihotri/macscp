namespace MacSCP.App.Models;

public partial interface IDialogs
{
    /// <summary>Asks what to do with copies of an earlier run. False when it could not be shown, so that the next start asks.</summary>
    bool Leftovers(LeftoversModel model);
}
