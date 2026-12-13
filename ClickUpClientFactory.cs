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
        return new ClickUpV2Client(CreateRequestAdapter(accessToken, httpClient));
    }

    /// <summary>
    /// Creates the v3 client used for API areas currently published only in v3.
    /// </summary>
    public static ClickUpV3Client CreateV3(string accessToken, HttpClient? httpClient = null)
    {
        return new ClickUpV3Client(CreateRequestAdapter(accessToken, httpClient));
    }

    /// <summary>
    /// Creates the authenticated Kiota request adapter used by both generated clients and
    /// catalog-driven requests.
    /// </summary>
    /// <param name="accessToken">ClickUp personal token or OAuth access token.</param>
    /// <param name="httpClient">Optional HTTP client whose timeout and handler should be used.</param>
    /// <returns>An authenticated Kiota HTTP request adapter.</returns>
    public static HttpClientRequestAdapter CreateRequestAdapter(string accessToken, HttpClient? httpClient = null)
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
