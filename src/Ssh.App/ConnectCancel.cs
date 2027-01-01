namespace Ssh.App;

/// <summary>One connect attempt's cancel, and whether the user cancelled it; any other end leaves <see cref="ByUser"/> false.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "A source without a timer holds nothing, and a late CancelByUser on a disposed one would throw.")]
internal sealed class ConnectCancel
{
    private readonly CancellationTokenSource _source = new();

    public CancellationToken Token => _source.Token;

    public bool ByUser { get; private set; }

    public void CancelByUser()
    {
        if (_source.IsCancellationRequested)
        {
            return;
        }

        ByUser = true;
        _ = _source.CancelAsync();
    }

    public void End() => _ = _source.CancelAsync();
}
