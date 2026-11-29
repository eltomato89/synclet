using System.Text;

namespace Synclet.Sync.Core.Naming;

/// <summary>The server's collision key: two siblings clash when their keys are equal (SYNC_API §4.3).</summary>
public static class NameKey
{
    public static string Of(string name) => name.Normalize(NormalizationForm.FormC).ToLowerInvariant();
}
