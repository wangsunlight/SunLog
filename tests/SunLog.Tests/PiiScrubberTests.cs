using System.Text.Json;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using Xunit;

namespace SunLog.Tests;

public sealed class PiiScrubberTests
{
    private readonly PiiScrubber _scrubber = new();

    [Fact]
    public void Scrub_RedactsAllFieldsIncludingStackTraceBreadcrumbsTagsAndNestedJsonElements()
    {
        // Deserialize via System.Text.Json so Properties contain genuine JsonElement values!
        var rawJson = """
        {
          "message": "Failed with Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcDEF1234567890 key sk-proj-1234567890abcdefghij stripe sk_live_998877665544332211 db postgres://admin:TopSecret99@db.local:5432/app",
          "stackTrace": "System.Exception: Bad conn Server=db;Password=AdoSecret88; at App.Connect() using sl_1234567890abcdef1234567890abcdef",
          "http": {
            "method": "POST",
            "url": "https://api.acme.dev/v1/login?token=UrlSecretToken999&page=1",
            "requestBody": "{\"username\":\"alice\",\"password\":\"mySuperPass!\",\"token\":\"abc123\"}",
            "headers": {
              "Authorization": "Bearer secret_token_value_123456789",
              "X-Request-Id": "req-001"
            }
          },
          "breadcrumbs": [
            {
              "category": "fetch",
              "message": "GET https://api.acme.dev/me?api_key=CrumbSecretKey888",
              "data": { "authorization": "Basic dXNlcjpwYXNzMTIzNDU2", "route": "/checkout" }
            }
          ],
          "tags": {
            "authToken": "TagSecretValue",
            "traceNote": "called with sk-live-tagsecret1234567890"
          },
          "properties": {
            "apiKey": "sk-live-secret1234567890abcdef",
            "safeField": "normal-value",
            "nested": {
              "clientSecret": "NestedSecret777",
              "note": "Bearer nested_bearer_token_1234567890",
              "items": ["safe", "https://x.io?password=ArrayItemPassword99"]
            }
          }
        }
        """;

        var deserialized = JsonSerializer.Deserialize<LogEvent>(rawJson, SunLogJson.Default)!;
        var clean = _scrubber.Scrub(deserialized);
        var serializedClean = JsonSerializer.Serialize(clean, SunLogJson.Default);

        // Verify ZERO secrets survived anywhere in the entire serialized LogEvent
        Assert.DoesNotContain("TopSecret99", serializedClean);
        Assert.DoesNotContain("sk-proj-1234567890abcdefghij", serializedClean);
        Assert.DoesNotContain("sk_live_998877665544332211", serializedClean);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", serializedClean);
        Assert.DoesNotContain("AdoSecret88", serializedClean);
        Assert.DoesNotContain("sl_1234567890abcdef1234567890abcdef", serializedClean);
        Assert.DoesNotContain("UrlSecretToken999", serializedClean);
        Assert.DoesNotContain("mySuperPass!", serializedClean);
        Assert.DoesNotContain("CrumbSecretKey888", serializedClean);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIzNDU2", serializedClean);
        Assert.DoesNotContain("TagSecretValue", serializedClean);
        Assert.DoesNotContain("sk-live-tagsecret1234567890", serializedClean);
        Assert.DoesNotContain("NestedSecret777", serializedClean);
        Assert.DoesNotContain("nested_bearer_token_1234567890", serializedClean);
        Assert.DoesNotContain("ArrayItemPassword99", serializedClean);

        // Verify safe metadata was preserved
        Assert.Equal("req-001", clean.Http!.Headers!["X-Request-Id"]);
        Assert.Equal("normal-value", clean.Properties["safeField"]);
        Assert.Equal("/checkout", clean.Breadcrumbs[0].Data!["route"]);
    }
}
