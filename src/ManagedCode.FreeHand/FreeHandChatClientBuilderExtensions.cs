using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand;

public static class FreeHandChatClientBuilderExtensions
{
    /// <summary>Install below MEAI function invocation and above the billed provider, once per active run.</summary>
    public static ChatClientBuilder UseFreeHand(this ChatClientBuilder builder, FreeHandOptions options,
        ToolDiscovery? discovery = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return builder.Use(inner => new FreeHandChatClient(inner, options, discovery));
    }
}
