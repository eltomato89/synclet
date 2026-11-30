namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// Cloud Files tests run one at a time: Windows' request timers (60 s without progress → CANCEL_FETCH_DATA) and the
/// cancel paths are timing-sensitive, and parallel sync roots and child processes made them flaky.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CloudFilesCollection
{
    public const string Name = "Cloud Files";
}
