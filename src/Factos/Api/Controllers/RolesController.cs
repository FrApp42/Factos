using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Api.Resources;
using Factos.Data;
using Factos.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using static Factos.Api.LaravelInput;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.Controllers;

/// Domains/Accounts RolesController (`apiResources roles`): the roles a company defines for
/// its members. Every query runs under Bouncer's scope; RolePolicy makes every action
/// owner-only, and preset copies (`owner`, `preset:*`) read-only.
public class RolesController(
    ApplicationDbContext db, CompanyContext context, Bouncer bouncer, BouncerRoles roles, AccountResources resources)
    : CompanyApiController
{
    private const string RoleModel = @"Silber\Bouncer\Database\Role";

    [HttpGet("api/v1/roles")]
    public async Task<IActionResult> Index()
    {
        if (!await Allows("viewAny", null, await context.IsOwnerAsync(context.User.Id)))
            return LaravelResponse.Forbidden();

        var query = roles.Roles();
        // Upstream hands `orderByField` to the database untouched (500 on an unknown
        // column or a missing direction); here only real columns sort, ascending by default.
        query = LaravelInput.OrderByColumn(query, db, Request.Query["orderByField"],
            Request.Query["orderBy"].ToString().Equals("desc", StringComparison.OrdinalIgnoreCase)) ?? query;
        // `$request->company_id` is truthy: only narrows, never crosses the scope.
        var companyId = Request.Query["company_id"].ToString();
        if (companyId is not ("" or "0"))
            query = int.TryParse(companyId, out var id) ? query.Where(r => r.Scope == id) : query.Where(r => false);

        var data = new List<Dictionary<string, object?>>();
        foreach (var role in await query.ToListAsync())
            data.Add(await resources.RoleAsync(role, roles));
        return Ok(new Dictionary<string, object?> { ["data"] = data });
    }

    [HttpPost("api/v1/roles")]
    public async Task<IActionResult> Store([FromBody] JsonElement body)
    {
        if (await Validate(body, null) is { } invalid)
            return invalid;
        if (!await Allows("create", null, await context.IsOwnerAsync(context.User.Id)))
            return LaravelResponse.Forbidden();

        var now = Timestamp.Now();
        var name = Name(body)!;
        // IsRole's creating hook: scope from Bouncer, title from the name.
        var role = new Role { Name = name, Title = BouncerTitles.Role(name), Scope = context.BouncerScope, CreatedAt = now, UpdatedAt = now };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        await roles.SyncGrantsAsync(role, AbilityNames(body));

        return StatusCode(StatusCodes.Status201Created, new Dictionary<string, object?> { ["data"] = await resources.RoleAsync(role, roles) });
    }

    [HttpGet("api/v1/roles/{id}")]
    public async Task<IActionResult> Show(string id)
    {
        if (await Find(id) is not { } role)
            return LaravelResponse.ModelNotFound(RoleModel, id);
        if (!await Allows("view", role, await context.IsOwnerAsync(context.User.Id) && InActiveCompany(role)))
            return LaravelResponse.Forbidden();
        return Ok(new Dictionary<string, object?> { ["data"] = await resources.RoleAsync(role, roles) });
    }

    [HttpPut("api/v1/roles/{id}")]
    [HttpPatch("api/v1/roles/{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] JsonElement body)
    {
        if (await Find(id) is not { } role)
            return LaravelResponse.ModelNotFound(RoleModel, id);
        // Kept as is: only PUT excuses the role from its own name.
        if (await Validate(body, HttpMethods.IsPut(Request.Method) ? role.Id : null) is { } invalid)
            return invalid;
        if (!await Allows("update", role, await MayChange(role)))
            return LaravelResponse.Forbidden();

        role.Name = Name(body)!;
        role.Title = BouncerTitles.Role(role.Name);
        role.UpdatedAt = Timestamp.Now();
        await db.SaveChangesAsync();
        await roles.SyncGrantsAsync(role, AbilityNames(body));

        return Ok(new Dictionary<string, object?> { ["data"] = await resources.RoleAsync(role, roles) });
    }

    [HttpDelete("api/v1/roles/{id}")]
    public async Task<IActionResult> Destroy(string id)
    {
        if (await Find(id) is not { } role)
            return LaravelResponse.ModelNotFound(RoleModel, id);
        if (!await Allows("delete", role, await MayChange(role)))
            return LaravelResponse.Forbidden();

        if (await roles.InUseAsync(role.Name))
            return new ObjectResult(new Dictionary<string, object?>
            {
                ["error"] = "role_attached_to_users",
                ["message"] = "Roles Attached to user",
            }) { StatusCode = StatusCodes.Status422UnprocessableEntity };

        await roles.DeleteAsync(role);
        return Ok(new Dictionary<string, object?> { ["success"] = true });
    }

    /// Implicit route binding, under TenantScope.
    private async Task<Role?> Find(string id)
        => long.TryParse(id, out var key) ? await roles.Roles().FirstOrDefaultAsync(r => r.Id == key) : null;

    private Task<bool> Allows(string ability, Role? role, bool policy)
        => bouncer.AllowsAsync(ability, new BouncerModel(Bouncer.RoleType, role?.Id), () => policy);

    private bool InActiveCompany(Role role) => (role.Scope ?? 0) == (context.CompanyId ?? 0);

    /// RolePolicy::mayChange(): owner, role of the active company, not a preset copy.
    private async Task<bool> MayChange(Role role)
        => await context.IsOwnerAsync(context.User.Id) && InActiveCompany(role) && AccountResources.PresetKey(role.Name) is null;

    /// TrimStrings: the name as Laravel reads it.
    private static string? Name(JsonElement body)
        => body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!.Trim()
            : null;

    /// array_column($request->abilities, 'ability').
    private static IEnumerable<string> AbilityNames(JsonElement body)
        => LaravelInput.Entries(body.GetProperty("abilities"))
            .Where(e => e.Value.ValueKind == JsonValueKind.Object && e.Value.TryGetProperty("ability", out _))
            .Select(e => LaravelInput.PhpString(e.Value.GetProperty("ability")));

    /// RoleRequest.
    private async Task<IActionResult?> Validate(JsonElement body, long? ignoreId)
    {
        var validator = new LaravelValidator();
        JsonElement name = default, abilities = default;
        var hasName = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out name);
        var hasAbilities = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("abilities", out abilities);

        if (!hasName || IsEmpty(name))
            validator.Required("name", null);
        else if (name.ValueKind != JsonValueKind.String)
            validator.Add("name", "The name field must be a string.");
        else
        {
            var value = Name(body)!;
            var scope = context.CompanyId;
            validator.Unique("name", await db.Roles.AnyAsync(r =>
                r.Name == value && r.Scope == scope && (ignoreId == null || r.Id != ignoreId)));
            if (AccountResources.PresetKey(value.ToLowerInvariant()) is not null)
                validator.Add("name", "This name is reserved for the role presets.");
        }

        if (!hasAbilities || IsEmpty(abilities))
            validator.Required("abilities", null);
        else if (abilities.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            // Upstream fails in array_column() (500); refused here instead of revoking everything.
            validator.Add("abilities", "The abilities field must be an array.");
        else
            foreach (var (key, value) in LaravelInput.Entries(abilities))
                if (IsEmpty(value))
                    validator.Required($"abilities.{key}", null);

        return validator.Failed ? validator.Result() : null;
    }
}
