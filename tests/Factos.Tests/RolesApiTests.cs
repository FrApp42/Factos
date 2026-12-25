using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Tests;

/// apiResource roles: RoleRequest, RolePolicy, RoleResource and RoleGrantWriter.
public class RolesApiTests : ApiTestBase
{
    private static object[] Grants(params string[] abilities) => abilities.Select(a => (object)new { ability = a }).ToArray();

    private async Task<JsonElement> Create(string name, params string[] abilities)
    {
        var response = await Client.PostAsJsonAsync("/api/v1/roles", new { name, abilities = Grants(abilities) });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("data");
    }

    [Fact]
    public async Task Owner_creates_a_role_with_its_grants()
    {
        await SignIn(company: CompanyA);

        var role = await Create("Sales Manager", "view-invoice", "dashboard", "not-in-catalog");

        Assert.Equal(["id", "name", "title", "level", "preset", "formatted_created_at", "abilities"], role.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Sales manager", role.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, role.GetProperty("preset").ValueKind);
        var abilities = role.GetProperty("abilities").EnumerateArray().ToList();
        Assert.Equal(["view-invoice", "dashboard"], abilities.Select(a => a.GetProperty("name").GetString()));
        var invoice = abilities[0];
        Assert.Equal(["id", "name", "title", "entity_id", "entity_type", "only_owned", "options", "scope", "created_at", "updated_at"],
            invoice.EnumerateObject().Select(p => p.Name));
        Assert.Equal("View invoice invoices", invoice.GetProperty("title").GetString());
        Assert.Equal("invoice", invoice.GetProperty("entity_type").GetString());
        Assert.Equal(CompanyA, invoice.GetProperty("scope").GetInt32());
        Assert.Equal("Dashboard", abilities[1].GetProperty("title").GetString());

        // Revoked entries are found or created too: one row per catalog entry in the company.
        await WithDb(async db => Assert.Equal(71, await db.Abilities.CountAsync(a => a.Scope == CompanyA)));
    }

    [Fact]
    public async Task Update_rewrites_name_title_and_grants()
    {
        await SignIn(company: CompanyA);
        var id = (await Create("clerk", "view-invoice", "view-estimate")).GetProperty("id").GetInt64();

        var response = await Client.PutAsJsonAsync($"/api/v1/roles/{id}", new { name = "clerk", abilities = Grants("view-estimate", "view-item") });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = (await Json(response)).GetProperty("data");
        Assert.Equal(["view-estimate", "view-item"], data.GetProperty("abilities").EnumerateArray().Select(a => a.GetProperty("name").GetString()).Order());
        // Kept as is: PATCH does not excuse the role from its own name.
        var patch = await Client.PatchAsJsonAsync($"/api/v1/roles/{id}", new { name = "clerk", abilities = Grants("view-item") });
        Assert.Equal("The name has already been taken.", (await Json(patch)).GetProperty("errors").GetProperty("name")[0].GetString());
    }

    [Fact]
    public async Task Validation_follows_RoleRequest()
    {
        await SignIn(company: CompanyA);

        var empty = (await Json(await Client.PostAsJsonAsync("/api/v1/roles", new { }))).GetProperty("errors");
        Assert.Equal("The name field is required.", empty.GetProperty("name")[0].GetString());
        Assert.Equal("The abilities field is required.", empty.GetProperty("abilities")[0].GetString());

        var reserved = await Client.PostAsJsonAsync("/api/v1/roles", new { name = "Owner", abilities = new object?[] { null } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reserved.StatusCode);
        var errors = (await Json(reserved)).GetProperty("errors");
        Assert.Equal("This name is reserved for the role presets.", errors.GetProperty("name")[0].GetString());
        Assert.Equal("The abilities.0 field is required.", errors.GetProperty("abilities.0")[0].GetString());

        await Create("clerk", "view-item");
        var taken = await Client.PostAsJsonAsync("/api/v1/roles", new { name = "clerk", abilities = Grants("view-item") });
        Assert.Equal("The name has already been taken.", (await Json(taken)).GetProperty("errors").GetProperty("name")[0].GetString());
    }

    [Fact]
    public async Task Members_without_abilities_are_refused_everywhere()
    {
        await SignIn("bob@example.com", CompanyA);

        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync("/api/v1/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync("/api/v1/roles", new { name = "x", abilities = Grants("view-item") })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.GetAsync($"/api/v1/roles/{OwnerRoleA}")).StatusCode);
    }

    [Fact]
    public async Task Index_lists_the_company_roles_and_show_hides_other_companies()
    {
        await WithDb(async db =>
        {
            db.Roles.Add(new Role { Name = "foreign", Title = "Foreign", Scope = CompanyB });
            await db.SaveChangesAsync();
        });
        await SignIn(company: CompanyA);
        await Create("clerk", "view-item");

        var names = (await GetJson("/api/v1/roles?orderByField=name&orderBy=desc")).GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("name").GetString());
        Assert.Equal(["owner", "clerk"], names);
        var owner = (await GetJson($"/api/v1/roles/{OwnerRoleA}")).GetProperty("data");
        Assert.Equal("owner", owner.GetProperty("preset").GetString());

        var foreign = await WithResult(db => db.Roles.Where(r => r.Name == "foreign").Select(r => r.Id).SingleAsync());
        var missing = await Client.GetAsync($"/api/v1/roles/{foreign}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal($@"No query results for model [Silber\Bouncer\Database\Role] {foreign}", (await Json(missing)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Presets_are_read_only_and_held_roles_are_not_deleted()
    {
        await SignIn(company: CompanyA);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.DeleteAsync($"/api/v1/roles/{OwnerRoleA}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Client.PutAsJsonAsync($"/api/v1/roles/{OwnerRoleA}", new { name = "boss", abilities = Grants("view-item") })).StatusCode);

        var id = (await Create("clerk", "view-item")).GetProperty("id").GetInt64();
        await WithDb(async db =>
        {
            db.AssignedRoles.Add(new AssignedRole { RoleId = id, EntityId = Bob, EntityType = "user", Scope = CompanyA });
            await db.SaveChangesAsync();
        });
        var held = await Client.DeleteAsync($"/api/v1/roles/{id}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, held.StatusCode);
        Assert.Equal("role_attached_to_users", (await Json(held)).GetProperty("error").GetString());

        await WithDb(db => db.AssignedRoles.Where(ar => ar.RoleId == id).ExecuteDeleteAsync());
        var deleted = await Client.DeleteAsync($"/api/v1/roles/{id}");
        Assert.True((await Json(deleted)).GetProperty("success").GetBoolean());
        await WithDb(async db => Assert.False(await db.Permissions.AnyAsync(p => p.EntityId == id && p.EntityType == "bouncer_role")));
    }

    private async Task<T> WithResult<T>(Func<Factos.Data.ApplicationDbContext, Task<T>> query)
    {
        T result = default!;
        await WithDb(async db => result = await query(db));
        return result;
    }
}
