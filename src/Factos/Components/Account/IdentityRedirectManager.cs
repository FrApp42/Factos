using Microsoft.AspNetCore.Components;

namespace Factos.Components.Account;

internal sealed class IdentityRedirectManager(NavigationManager navigationManager)
{
    public void RedirectTo(string? uri)
    {
        uri ??= "";

        // Prevent open redirects: only the path of an absolute URL is kept. Its origin is not compared
        // with ours, which a TLS-terminating proxy makes differ (https in the browser, http here).
        if (!Uri.IsWellFormedUriString(uri, UriKind.Relative)
            || uri.StartsWith("//", StringComparison.Ordinal))
        {
            uri = Uri.TryCreate(uri, UriKind.Absolute, out Uri? absolute)
                    && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
                ? "/" + absolute.PathAndQuery.TrimStart('/')
                : "";
        }

        navigationManager.NavigateTo(uri);
    }
}
