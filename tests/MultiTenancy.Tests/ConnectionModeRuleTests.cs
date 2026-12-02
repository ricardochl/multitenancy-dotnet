using Microsoft.AspNetCore.Http;

namespace MultiTenancy.Tests;

public class ConnectionModeRuleTests
{
    private static HttpContext Http(string method, params object[] metadata)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        if (metadata.Length > 0)
            http.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));
        return http;
    }

    [Theory]
    [InlineData("GET", ConnectionMode.Read)]
    [InlineData("HEAD", ConnectionMode.Read)]
    [InlineData("POST", ConnectionMode.Write)]
    [InlineData("PUT", ConnectionMode.Write)]
    [InlineData("DELETE", ConnectionMode.Write)]
    public void By_http_method(string method, ConnectionMode expected) =>
        Assert.Equal(expected, ConnectionModeRule.Resolve(Http(method)));

    [Fact]
    public void Outside_a_request_uses_the_primary() =>
        Assert.Equal(ConnectionMode.Write, ConnectionModeRule.Resolve(null));

    [Fact]
    public void UsePrimary_wins_over_GET() =>
        Assert.Equal(ConnectionMode.Write, ConnectionModeRule.Resolve(Http("GET", new UsePrimaryAttribute())));

    [Fact]
    public void UseReadReplica_wins_over_POST() =>
        Assert.Equal(ConnectionMode.Read, ConnectionModeRule.Resolve(Http("POST", new UseReadReplicaAttribute())));
}
