using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DawaiSehat.Prescription.Features.Prescriptions;
using DawaiSehat.Prescription.Tests.Integration;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;

namespace DawaiSehat.Prescription.Tests.Auth;

// GET /prescriptions with real tokens. Needs Docker (real PostgreSQL).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class PrescriptionListTests(PostgresFixture postgres)
{
    [Fact] // PX-30
    public async Task Get_WithoutToken_Returns401()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());

        var response = await app.CreateClient().GetAsync("/prescriptions");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-31
    public async Task Get_WithValidToken_Returns200AndAnEmptyList()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());

        var response = await app.CreateClientFor(Guid.NewGuid()).GetAsync("/prescriptions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<List<PrescriptionSummary>>()).Should().BeEmpty();
    }

    [Fact] // PX-32
    public async Task Get_TokenSignedWithAnotherKey_Returns401()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", app.CreateToken(Guid.NewGuid(), signingKey: TestApp.NewSigningKey()));

        (await client.GetAsync("/prescriptions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-33
    public async Task Get_TokenForAnotherAudienceOrIssuer_Returns401()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());
        var wrongAudience = app.CreateClient();
        wrongAudience.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", app.CreateToken(Guid.NewGuid(), audience: "someone-else"));
        var wrongIssuer = app.CreateClient();
        wrongIssuer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", app.CreateToken(Guid.NewGuid(), issuer: "someone-else"));

        (await wrongAudience.GetAsync("/prescriptions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await wrongIssuer.GetAsync("/prescriptions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-34
    public async Task Get_ReturnsOnlyThePrescriptionsOfTheCaregiverInTheSubClaim()
    {
        var (mine, other) = (Guid.NewGuid(), Guid.NewGuid());
        var myDraft = NewDraft(mine);
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());
        await using (var db = app.CreateDbContext())
        {
            db.Prescriptions.AddRange(myDraft, NewDraft(other));
            await db.SaveChangesAsync();
        }

        // A caregiver id in the query string must be ignored: the id comes from the token only.
        var response = await app.CreateClientFor(mine).GetAsync($"/prescriptions?caregiverId={other}");

        var list = await response.Content.ReadFromJsonAsync<List<PrescriptionSummary>>();
        list.Should().ContainSingle().Which.Id.Should().Be(myDraft.Id);
    }

    [Fact] // PX-35
    public async Task Get_ExpiredToken_Returns401()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());

        var response = await ClientWith(app, app.CreateTokenWithSub(Guid.NewGuid().ToString(), expired: true)).GetAsync("/prescriptions");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact] // PX-36
    public async Task Get_TokenWithAnotherAlgorithm_Returns401()
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());

        // Right key, issuer and audience, but HS512: only HS256 is accepted (same as Care).
        var token = app.CreateTokenWithSub(Guid.NewGuid().ToString(), algorithm: SecurityAlgorithms.HmacSha512);

        (await ClientWith(app, token).GetAsync("/prescriptions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory] // PX-37
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public async Task Get_TokenWithoutAUsableSub_Returns401(string? sub)
    {
        using var app = new TestApp(await postgres.CreateMigratedDatabaseAsync());

        var response = await ClientWith(app, app.CreateTokenWithSub(sub)).GetAsync("/prescriptions");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static HttpClient ClientWith(TestApp app, string token)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Domain.PrescriptionDraft NewDraft(Guid caregiverId) => new()
    {
        Id = Guid.NewGuid(),
        CaregiverId = caregiverId,
        Image = [1, 2, 3],
        ContentType = "image/jpeg",
        SizeBytes = 3,
        Status = Domain.PrescriptionStatus.Draft,
        CreatedAt = DateTime.UtcNow,
    };
}
