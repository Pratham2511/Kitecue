using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitecue.Providers;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Kitecue.Tests.Contracts;

public sealed class SubscriptionTests
{
    [Fact]
    public async Task ValidateIdTokenAndRejectWrongNonceAudienceIssuerAndExpiry()
    {
        using var rsa=RSA.Create(2048);
        var key=new RsaSecurityKey(rsa){KeyId="test"};
        var publicKey=new RsaSecurityKey(rsa.ExportParameters(false)){KeyId="test"};
        var jwks=JsonSerializer.Serialize(new {keys=new[]{JsonWebKeyConverter.ConvertFromRSASecurityKey(publicKey)}});
        string Sign(string issuer="https://auth.openai.com",int minutes=5) =>
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
                Subject=new System.Security.Claims.ClaimsIdentity([new("sub","user1"),new("nonce","challenge")]),
                Issuer=issuer, Audience="issued-id", NotBefore=DateTime.UtcNow.AddHours(-1),
                IssuedAt=DateTime.UtcNow.AddHours(-1), Expires=DateTime.UtcNow.AddMinutes(minutes),
                SigningCredentials=new SigningCredentials(key,SecurityAlgorithms.RsaSha256)
            });
        var valid=Sign();
        Assert.Equal("user1",(await ChatGptPlan.ValidateAsync(valid,"issued-id","challenge",jwks)).Subject);
        foreach (var bad in new[]{(valid,"wrong","challenge"), (valid,"issued-id","wrong"),
                 (Sign("https://invalid.example"),"issued-id","challenge"),(Sign(minutes:-30),"issued-id","challenge")})
            await Assert.ThrowsAsync<InvalidOperationException>(()=>ChatGptPlan.ValidateAsync(bad.Item1,bad.Item2,bad.Item3,jwks));
    }

    [Fact]
    public async Task PartialResponsesAreNeverSuccess()
    {
        const string text="data: {\"type\":\"response.output_text.delta\",\"delta\":\"Tokyo\"}\n\n";
        const string done="data: {\"type\":\"response.completed\"}\n\n";
        static MemoryStream Stream(string s)=>new(Encoding.UTF8.GetBytes(s));
        Assert.Equal("Tokyo",await ChatGptPlan.ReadReplyAsync(Stream(text+done),TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ChatGptPlan.ReadReplyAsync(Stream(text),TestContext.Current.CancellationToken));
        Assert.Equal("Tokyo", AntigravityPlan.ReadReply("""
            {"event":"init"}
            {"event":"result","result":{"status":"SUCCESS","response":"Tokyo"}}
            """));
        Assert.Throws<InvalidOperationException>(()=>AntigravityPlan.ReadReply("""{"event":"result","result":{"status":"ERROR","response":"no"}}"""));
    }

    [Fact]
    public async Task MissingPlanPermissionStopsBeforeNetwork()
    {
        var store=new InMemoryCredentialStore();
        var plan=new ChatGptPlan(store);
        Assert.False(plan.Connected);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>plan.ModelsAsync(TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task LocalCallbackRejectsWrongStateAndHonorsDenial()
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var plan=new ChatGptPlan(new InMemoryCredentialStore());
        var opened=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow=plan.AuthorizeAsync(false,url=>opened.SetResult(url),timeout.Token);
        var uri=new Uri(await opened.Task.WaitAsync(timeout.Token));
        var args=System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("auth.openai.com",uri.Host);
        Assert.Equal("dynamic_agent_client",args["client_id"]);
        Assert.Equal("S256",args["code_challenge_method"]);
        var callback=args["redirect_uri"];
        Assert.Equal("127.0.0.1",new Uri(callback!).Host);
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false});
        using var wrong=await http.GetAsync(callback+"?state=incorrect&code=unused",timeout.Token);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest,wrong.StatusCode);
        using var denied=await http.GetAsync(callback+"?state="+args["state"]+"&error=access_denied",timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>flow);
        Assert.False(plan.Connected);
    }
}
