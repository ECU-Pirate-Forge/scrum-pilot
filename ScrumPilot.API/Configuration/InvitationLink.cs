namespace ScrumPilot.API.Configuration;

internal static class InvitationLink
{
    public static bool TryGetBaseUri(string? configuredUrl, IHostEnvironment environment, out Uri? uri)
    {
        return Uri.TryCreate(configuredUrl, UriKind.Absolute, out uri)
            && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Scheme == Uri.UriSchemeHttps
                || (uri.Scheme == Uri.UriSchemeHttp && environment.IsDevelopment() && uri.IsLoopback));
    }

    public static string Build(
        Uri baseUri,
        string token,
        int? defaultOrganizationId = null,
        int? defaultProjectId = null)
    {
        var builder = new UriBuilder(baseUri);
        var parameters = new List<string>
        {
            $"token={Uri.EscapeDataString(token)}"
        };
        if (defaultOrganizationId.HasValue)
        {
            parameters.Add(
                $"defaultOrganizationId={defaultOrganizationId.Value}");
        }
        if (defaultProjectId.HasValue)
        {
            parameters.Add(
                $"defaultProjectId={defaultProjectId.Value}");
        }
        builder.Query = string.Join(
            '&',
            new[]
            {
                builder.Query.TrimStart('?'),
                string.Join('&', parameters)
            }.Where(value => value.Length > 0));
        return builder.Uri.AbsoluteUri;
    }
}
