using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;

namespace Waypoint.IntegrationTests.Support;

public static class HttpHelpers
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>GETs a page and parses it. Fails the test unless the status is 200.</summary>
    public static async Task<IDocument> GetPageAsync(this HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url} returned {(int)response.StatusCode}. Location: {response.Headers.Location}\n{Trim(html)}");
        return await ParseAsync(html);
    }

    /// <summary>
    /// Submits a server-rendered form the way a browser would: GET the page, find the form by its
    /// <c>@formname</c>, carry over its hidden fields (antiforgery token, handler name) and POST.
    /// A successful command normally answers 302 (Post/Redirect/Get); a validation failure re-renders with 200.
    /// </summary>
    public static async Task<HttpResponseMessage> PostFormAsync(this HttpClient client, string pageUrl, string formName, Dictionary<string, string> fields)
    {
        var document = await client.GetPageAsync(pageUrl);
        var form = document.Forms.FirstOrDefault(f => f.QuerySelector($"input[name='_handler'][value='{formName}']") is not null)
            ?? throw new Xunit.Sdk.XunitException($"No form named '{formName}' on {pageUrl}. Forms: {string.Join(", ", document.QuerySelectorAll("input[name='_handler']").Select(i => i.GetAttribute("value")))}");

        var values = new List<KeyValuePair<string, string>>();
        foreach (var hidden in form.QuerySelectorAll("input[type='hidden']").OfType<IHtmlInputElement>())
        {
            values.Add(new(hidden.Name!, hidden.Value));
        }

        values.AddRange(fields);
        var action = form.GetAttribute("action") is { Length: > 0 } explicitAction ? explicitAction : pageUrl;
        return await client.PostAsync(action, new FormUrlEncodedContent(values));
    }

    /// <summary>Posts a form and asserts the redirect that signals success. Returns the redirect target.</summary>
    public static async Task<string> PostFormExpectingRedirectAsync(this HttpClient client, string pageUrl, string formName, Dictionary<string, string> fields)
    {
        var response = await client.PostFormAsync(pageUrl, formName, fields);
        if (response.StatusCode != HttpStatusCode.Found)
        {
            var document = await ParseAsync(await response.Content.ReadAsStringAsync());
            var errors = string.Join(" | ", document.QuerySelectorAll(".alert-danger, .field-error").Select(e => e.TextContent.Trim()));
            Assert.Fail($"POST {pageUrl} [{formName}] returned {(int)response.StatusCode}, expected 302. Errors on page: {errors}");
        }

        return response.RedirectPath();
    }

    /// <summary>The redirect target as path + query, whether the server sent an absolute or a relative Location.</summary>
    public static string RedirectPath(this HttpResponseMessage response)
    {
        var location = response.Headers.Location ?? throw new Xunit.Sdk.XunitException($"Expected a redirect, got {(int)response.StatusCode} without a Location header.");
        return location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
    }

    public static async Task<IDocument> ReadPageAsync(this HttpResponseMessage response) =>
        await ParseAsync(await response.Content.ReadAsStringAsync());

    public static async Task<T> ReadJsonAsync<T>(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Expected success, got {(int)response.StatusCode}: {Trim(body)}");
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new Xunit.Sdk.XunitException("Response body was null.");
    }

    public static Task<HttpResponseMessage> PostJsonAsync<T>(this HttpClient client, string url, T body) =>
        client.PostAsJsonAsync(url, body, Json);

    public static Task<HttpResponseMessage> PutJsonAsync<T>(this HttpClient client, string url, T body) =>
        client.PutAsJsonAsync(url, body, Json);

    /// <summary>A client that authenticates with an API key instead of a session cookie.</summary>
    public static HttpClient WithBearer(this HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>All visible text of the page, whitespace-collapsed — for "the page mentions X" assertions.</summary>
    public static string Text(this IDocument document) =>
        string.Join(' ', (document.Body?.TextContent ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static Task<IDocument> ParseAsync(string html) =>
        BrowsingContext.New(Configuration.Default).OpenAsync(request => request.Content(html));

    private static string Trim(string text) => text.Length > 1500 ? text[..1500] + "…" : text;
}
