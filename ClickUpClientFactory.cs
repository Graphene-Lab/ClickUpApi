using ClickUpAPI.Client.V2;
using ClickUpAPI.Client.V3;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;

namespace ClickUpAPI;

/// <summary>
/// Creates authenticated Kiota clients for ClickUp's v2 and v3 APIs.
/// </summary>
public static class ClickUpClientFactory
{
    private const string ClickUpApiHost = "api.clickup.com";

    /// <summary>
    /// Creates the v2 client used for established ClickUp task-management APIs.
    /// </summary>
    public static ClickUpV2Client CreateV2(string accessToken, HttpClient? httpClient = null)
    {
        return new ClickUpV2Client(CreateAdapter(accessToken, httpClient));
    }

    /// <summary>
    /// Creates the v3 client used for API areas currently published only in v3.
    /// </summary>
    public static ClickUpV3Client CreateV3(string accessToken, HttpClient? httpClient = null)
    {
        return new ClickUpV3Client(CreateAdapter(accessToken, httpClient));
    }

    private static HttpClientRequestAdapter CreateAdapter(string accessToken, HttpClient? httpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var authenticationProvider = new ApiKeyAuthenticationProvider(
            accessToken,
            "Authorization",
            ApiKeyAuthenticationProvider.KeyLocation.Header,
            ClickUpApiHost);

        return new HttpClientRequestAdapter(
            authenticationProvider,
            httpClient: httpClient);
    }
}
