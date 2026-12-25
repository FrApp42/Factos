using System.Globalization;
using System.Text.Json;
using Factos.Api.Authorization;
using Factos.Api.Resources;
using Factos.Data;
using Factos.Data.Entities;
using Factos.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using static Factos.Api.LaravelInput;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.Controllers;

/// Domains/Accounts MembersController + MemberService: the accounts of the active company.
/// UserPolicy makes everything owner-only, and acting on a member needs them to belong to
/// the active company. MemberRequest authorizes before it validates.
public class MembersController(
    ApplicationDbContext db, CompanyContext context, Bouncer bouncer, AccountResources resources,
    UserManager<ApplicationUser> users) : CompanyApiController
{
    private const string UserModel = @"App\Domains\Accounts\Models\User";

    [HttpGet("api/v1/members")]
    public async Task<IActionResult> Index()
    {
        if (!await Allows("viewAny", null, await IsOwner()))
            return LaravelResponse.Forbidden();

        var query = InCompany().Where(u => u.Id != context.User.Id);
        foreach (var (filter, apply) in new (string, Func<IQueryable<ApplicationUser>, string, IQueryable<ApplicationUser>>)[]
                 {
                     ("search", Search),
                     ("display_name", (q, v) => q.Where(u => EF.Functions.Like(u.Name, $"%{v}%"))),
                     ("email", (q, v) => q.Where(u => EF.Functions.Like(u.Email!, $"%{v}%"))),
                     ("phone", (q, v) => q.Where(u => EF.Functions.Like(u.Phone!, $"%{v}%"))),
                 })
            if (Filled(Request.Query[filter]) is { } value)
                query = apply(query, value);

        if (Filled(Request.Query["role"]) is { } role)
        {
            var scope = context.BouncerScope;
            var roleId = long.TryParse(role, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
            query = query.Where(u => db.AssignedRoles.Any(ar =>
                ar.EntityType == Bouncer.UserType && ar.EntityId == u.Id && ar.RoleId == roleId &&
                (scope == null || ar.Scope == null || ar.Scope == scope) &&
                db.Roles.Any(r => r.Id == ar.RoleId && (scope == null || r.Scope == null || r.Scope == scope))));
        }

        // SafeOrderBy (field or `name`, `asc` or else `desc`), then latest().
        string? field = Filled(Request.Query["orderByField"]), direction = Filled(Request.Query["orderBy"]);
        var sorted = field is null && direction is null
            ? null
            : LaravelInput.OrderByColumn(query, db, field ?? "name", !string.Equals(direction ?? "asc", "asc", StringComparison.OrdinalIgnoreCase));
        query = sorted?.ThenByDescending(u => u.CreatedAt) ?? query.OrderByDescending(u => u.CreatedAt);

        var perPage = int.TryParse(Request.Query["limit"], out var limit) ? limit : 10;
        return Ok(await LaravelResponse.PaginateAsync(query, Request, u => resources.UserAsync(u), perPage,
            new() { ["user_total_count"] = await InCompany().CountAsync() }));
    }

    [HttpPost("api/v1/members")]
    public async Task<IActionResult> Store([FromBody] JsonElement body)
    {
        if (!await Allows("create", null, await IsOwner()))
            return LaravelResponse.Forbidden();
        var managed = await ManagedCompanyIdsAsync();
        if (await ValidateAsync(body, null, managed) is { } invalid)
            return invalid;

        var now = Timestamp.Now();
        var member = new ApplicationUser
        {
            Name = Text(body, "name")!,
            Email = Text(body, "email"),
            Phone = Text(body, "phone"),
            CreatorId = context.User.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        InvoiceShelfImport.CompleteIdentity(member);
        member.PasswordHash = users.PasswordHasher.HashPassword(member, Text(body, "password")!);
        db.Users.Add(member);
        await db.SaveChangesAsync();
        db.UserSettings.Add(new UserSetting { UserId = member.Id, Key = "language", Value = "default", CreatedAt = now, UpdatedAt = now });

        var memberships = Memberships(body);
        foreach (var (companyId, _) in memberships)
            db.UserCompanies.Add(new UserCompany { UserId = member.Id, CompanyId = companyId, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        await GrantRolesAsync(member.Id, memberships);

        return StatusCode(StatusCodes.Status201Created, new Dictionary<string, object?> { ["data"] = await resources.UserAsync(member) });
    }

    [HttpGet("api/v1/members/{id}")]
    public async Task<IActionResult> Show(string id)
    {
        if (await Find(id) is not { } member)
            return LaravelResponse.ModelNotFound(UserModel, id);
        if (!await Allows("view", member, await MayActOn(member)))
            return LaravelResponse.Forbidden();
        return Ok(new Dictionary<string, object?> { ["data"] = await resources.UserAsync(member) });
    }

    [HttpPut("api/v1/members/{id}")]
    [HttpPatch("api/v1/members/{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] JsonElement body)
    {
        if (await Find(id) is not { } member)
            return LaravelResponse.ModelNotFound(UserModel, id);
        if (!await Allows("update", member, await MayActOn(member)))
            return LaravelResponse.Forbidden();
        var managed = await ManagedCompanyIdsAsync();
        if (await ValidateAsync(body, member, managed) is { } invalid)
            return invalid;

        member.Name = Text(body, "name")!;
        if (Has(body, "phone"))
            member.Phone = Text(body, "phone");
        if (!string.Equals(member.Email, Text(body, "email"), StringComparison.Ordinal))
        {
            member.Email = member.UserName = Text(body, "email");
            member.NormalizedEmail = member.NormalizedUserName = member.Email!.ToUpperInvariant();
        }
        if (Text(body, "password") is { } password)
        {
            member.PasswordHash = users.PasswordHasher.HashPassword(member, password);
            member.SecurityStamp = Guid.NewGuid().ToString("N");
            // A new password signs the member out of the API everywhere.
            await db.PersonalAccessTokens.Where(t => t.TokenableType == "user" && t.TokenableId == member.Id).ExecuteDeleteAsync();
        }
        member.UpdatedAt = Timestamp.Now();

        // Memberships in companies the caller does not own stay as they are.
        var memberships = Memberships(body);
        var current = await db.UserCompanies.Where(uc => uc.UserId == member.Id && uc.CompanyId != null)
            .Select(uc => uc.CompanyId!.Value).ToListAsync();
        var wanted = current.Where(c => !managed.Contains(c)).Concat(memberships.Select(m => m.CompanyId)).Distinct().ToList();
        var detached = current.Except(wanted).ToList();
        await db.UserCompanies.Where(uc => uc.UserId == member.Id && detached.Contains(uc.CompanyId!.Value)).ExecuteDeleteAsync();
        var now = Timestamp.Now();
        foreach (var companyId in wanted.Except(current))
            db.UserCompanies.Add(new UserCompany { UserId = member.Id, CompanyId = companyId, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        // Otherwise an invitation back into the company would restore the old role.
        foreach (var companyId in detached)
            await bouncer.SyncRolesInAsync(companyId, member.Id);
        await GrantRolesAsync(member.Id, memberships);

        return Ok(new Dictionary<string, object?> { ["data"] = await resources.UserAsync(member) });
    }

    /// Ids outside the active company are skipped silently, like upstream.
    [HttpPost("api/v1/members/delete")]
    public async Task<IActionResult> Delete([FromBody] JsonElement body)
    {
        var validator = new LaravelValidator();
        body.TryGetProperty("users", out var submitted);
        if (body.ValueKind != JsonValueKind.Object || IsEmpty(submitted))
            return validator.Required("users", null).Result();
        var ids = submitted.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            ? LaravelInput.Entries(submitted).ToList()
            : [("0", submitted)];
        var wanted = new List<int>();
        foreach (var (key, value) in ids)
        {
            if (IsEmpty(value))
                validator.Required($"users.{key}", null);
            else if (int.TryParse(LaravelInput.PhpString(value), NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
                     && await db.Users.AnyAsync(u => u.Id == userId))
                wanted.Add(userId);
            else
                validator.Add($"users.{key}", $"The selected users.{key} is invalid.");
        }
        if (validator.Failed)
            return validator.Result();
        if (!await Allows("delete multiple users", null, await IsOwner()))
            return LaravelResponse.Forbidden();

        var targets = await InCompany().Where(u => wanted.Contains(u.Id)).ToListAsync();
        foreach (var member in targets)
        {
            // Upstream fails on the companies.owner_id foreign key (500): an owner stays.
            if (await db.Companies.AnyAsync(c => c.OwnerId == member.Id))
                continue;
            await ClearReferencesAsync(member.Id);
            await db.PersonalAccessTokens.Where(t => t.TokenableType == "user" && t.TokenableId == member.Id).ExecuteDeleteAsync();
            await db.AssignedRoles.Where(ar => ar.EntityType == Bouncer.UserType && ar.EntityId == member.Id).ExecuteDeleteAsync();
            await db.UserSettings.Where(s => s.UserId == member.Id).ExecuteDeleteAsync();
            db.Users.Remove(member);
            await db.SaveChangesAsync();
        }
        return Ok(new Dictionary<string, object?> { ["success"] = true });
    }

    /// EloquentMemberReferencesCleaner: the documents a member authored lose their author
    /// rather than going with them.
    private async Task ClearReferencesAsync(int userId)
    {
        await db.Invoices.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Estimates.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Customers.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.RecurringInvoices.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Expenses.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Payments.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Items.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Suppliers.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.Bills.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.SupplierCredits.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.SupplierPayments.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
        await db.SupplierRefunds.Where(x => x.CreatorId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatorId, (int?)null));
    }

    /// User::whereCompany(): members of the company the (rewritten) header names.
    private IQueryable<ApplicationUser> InCompany()
    {
        var companyId = context.CompanyId;
        return db.Users.Where(u => db.UserCompanies.Any(uc => uc.UserId == u.Id && uc.CompanyId == companyId));
    }

    /// whereSearch(): every space-separated term in the name, the email or the phone.
    private static IQueryable<ApplicationUser> Search(IQueryable<ApplicationUser> query, string search)
    {
        foreach (var term in search.Split(' '))
        {
            var needle = $"%{term}%";
            query = query.Where(u => EF.Functions.Like(u.Name, needle) || EF.Functions.Like(u.Email!, needle) || EF.Functions.Like(u.Phone!, needle));
        }
        return query;
    }

    /// Implicit route binding: any account, whatever its company.
    private async Task<ApplicationUser?> Find(string id)
        => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) ? await db.Users.FindAsync(key) : null;

    private Task<bool> IsOwner() => context.IsOwnerAsync(context.User.Id);

    private Task<bool> Allows(string ability, ApplicationUser? member, bool policy)
        => bouncer.AllowsAsync(ability, new BouncerModel(Bouncer.UserType, member?.Id), () => policy);

    /// UserPolicy::mayActOn(): owner, and the member belongs to the active company.
    private async Task<bool> MayActOn(ApplicationUser member)
        => await IsOwner() && context.CompanyId is { } companyId
           && await db.UserCompanies.AnyAsync(uc => uc.UserId == member.Id && uc.CompanyId == companyId);

    private Task<List<int>> ManagedCompanyIdsAsync()
        => db.Companies.Where(c => c.OwnerId == context.User.Id).Select(c => c.Id).ToListAsync();

    /// MemberService::grantRoles(): in each company, the member holds exactly the named role.
    private async Task GrantRolesAsync(int memberId, List<(int CompanyId, string Role)> memberships)
    {
        foreach (var (companyId, role) in memberships)
            await bouncer.SyncRolesInAsync(companyId, memberId, role);
    }

    /// validated('companies'): ids and roles, once validation passed.
    private static List<(int CompanyId, string Role)> Memberships(JsonElement body)
        => LaravelInput.Entries(body.GetProperty("companies"))
            .Select(e => (int.Parse(LaravelInput.PhpString(e.Value.GetProperty("id")), CultureInfo.InvariantCulture), e.Value.GetProperty("role").GetString()!))
            .ToList();

    /// MemberRequest: rules, then the after() hook on shared members' credentials.
    private async Task<IActionResult?> ValidateAsync(JsonElement body, ApplicationUser? member, List<int> managed)
    {
        var editing = member is not null && HttpMethods.IsPut(Request.Method);
        var validator = new LaravelValidator().Required("name", Text(body, "name"));

        var email = Text(body, "email");
        validator.Required("email", email).IdnEmail("email", email);
        if (!validator.Has("email") && email is not null)
        {
            // Compared on Identity's normalized address: its user-name index is unique.
            var normalized = email.ToUpperInvariant();
            var ignored = editing ? member!.Id : 0;
            validator.Unique("email", await db.Users.AnyAsync(u => u.NormalizedEmail == normalized && u.Id != ignored));
        }

        var password = Text(body, "password");
        if (!editing)
            validator.Required("password", password);
        validator.Min("password", password, 8);

        body.TryGetProperty("companies", out var companies);
        if (body.ValueKind != JsonValueKind.Object || IsEmpty(companies))
            validator.Required("companies", null);
        else if (companies.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            validator.Add("companies", "The companies field must be an array.");
        else
        {
            var entries = LaravelInput.Entries(companies).ToList();
            var ids = entries.Select(e => Member(e.Value, "id")).ToList();
            foreach (var (key, value) in entries)
            {
                var id = Member(value, "id");
                var field = $"companies.{key}.id";
                if (id is null || IsEmpty(id.Value))
                {
                    validator.Required(field, null);
                    continue;
                }
                var text = LaravelInput.PhpString(id.Value);
                var isInt = id.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String
                            && int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
                if (!isInt)
                    validator.Add(field, $"The {field} field must be an integer.");
                if (ids.Count(other => other is { } o && LaravelInput.PhpString(o) == text) > 1)
                    validator.Add(field, $"The {field} field has a duplicate value.");
                if (!managed.Select(m => m.ToString(CultureInfo.InvariantCulture)).Contains(text))
                    validator.Add(field, $"The selected {field} is invalid.");
            }
            foreach (var (key, value) in entries)
            {
                var role = Member(value, "role");
                var field = $"companies.{key}.role";
                if (role is null || IsEmpty(role.Value))
                {
                    validator.Required(field, null);
                    continue;
                }
                if (role.Value.ValueKind != JsonValueKind.String)
                    validator.Add(field, $"The {field} field must be a string.");
                // RoleExistsInCompany: the role, by name, among that company's own roles.
                var companyId = Member(value, "id") is { } cid && decimal.TryParse(LaravelInput.PhpString(cid), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                    ? (int?)n : null;
                var name = role.Value.ValueKind == JsonValueKind.String ? role.Value.GetString() : null;
                if (name is null || companyId is null || !await db.Roles.AnyAsync(r => r.Name == name && r.Scope == companyId))
                    validator.Add(field, "This role does not exist in that company.");
            }
        }

        // The credentials of someone who also works for another company are not the owner's to change.
        if (editing && await db.UserCompanies.AnyAsync(uc => uc.UserId == member!.Id && uc.CompanyId != null && !managed.Contains(uc.CompanyId.Value))
            && (password is not null || !string.Equals(email ?? "", member!.Email ?? "", StringComparison.OrdinalIgnoreCase)))
            validator.Add("email", "This member also belongs to a company you do not own, so their email and password cannot be changed here.");

        return validator.Failed ? validator.Result() : null;
    }

    private static JsonElement? Member(JsonElement value, string key)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : null;

    /// `$request->filled()`-style truthiness of a query value ("0" and "" are false in PHP).
    private static string? Filled(string? value) => string.IsNullOrEmpty(value) || value == "0" ? null : value;
}
