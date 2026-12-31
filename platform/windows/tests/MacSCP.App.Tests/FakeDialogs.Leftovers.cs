using MacSCP.App.Models;

namespace MacSCP.App.Tests;

internal sealed partial class FakeDialogs
{
    public Func<LeftoversModel, bool> OnLeftovers = m => throw new InvalidOperationException("Unexpected question about copies: " + string.Join(", ", m.Rows));
    public bool Leftovers(LeftoversModel model) => OnLeftovers(model);
}
