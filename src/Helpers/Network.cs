using Windows.Networking.Connectivity;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Whether Windows says the current connection costs money: a phone hotspot, a metered plan, one
/// roaming, or one close to its data limit. The automatic downloads pause while it does
/// (Settings › Download attachments), and resume when the connection changes again.
/// </summary>
public static class Network
{
    public static bool IsMetered()
    {
        var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
        if (cost is null) return false;
        return cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable
            || cost.Roaming || cost.OverDataLimit || cost.ApproachingDataLimit;
    }
}
