using Factos.Data;
using Factos.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Factos.Api.Authorization;

/// Port of silber/bouncer 1.0.4, the authorization engine InvoiceShelf runs before its
/// policies (Gate::before). Abilities reach a user through a role, directly, or through
/// "everyone" permissions, all filtered by the current scope (the company).
public class Bouncer(ApplicationDbContext db, CompanyContext context)
{
    /// Morph aliases from InvoiceShelf's ModelIdentityMap.
    public const string UserType = "user";
    public const string RoleType = "bouncer_role";

    public const string Unauthorized = "This action is unauthorized.";

    /// Gate::authorize(): Bouncer decides first — an explicit forbid denies, an allow
    /// grants — and only when it has no opinion does the policy decide. Factos-only: a
    /// token restricted at login never goes beyond its own abilities, whatever the user may do.
    public async Task<bool> AllowsAsync(string ability, BouncerModel? model, Func<bool> policy)
        => context.TokenCan(ability) && (await CheckAsync(context.User.Id, ability, model) ?? policy());

    /// The same, for policies that query (most call Bouncer themselves).
    public async Task<bool> AllowsAsync(string ability, BouncerModel? model, Func<Task<bool>> policy)
        => context.TokenCan(ability) && (await CheckAsync(context.User.Id, ability, model) ?? await policy());

    /// BouncerFacade::can() inside a policy: allowed only when Bouncer says so.
    public async Task<bool> CanAsync(string ability, BouncerModel? model)
        => context.TokenCan(ability) && await CheckAsync(context.User.Id, ability, model) == true;

    /// Clipboard::checkGetId(): false when forbidden, true when allowed, null when Bouncer
    /// has no ability on file for the request.
    public async Task<bool?> CheckAsync(int userId, string ability, BouncerModel? model)
    {
        if (await HasAbilityQuery(userId, ability, model, allowed: false).AnyAsync())
            return false;
        if (await HasAbilityQuery(userId, ability, model, allowed: true).AnyAsync())
            return true;
        return null;
    }

    private IQueryable<Ability> HasAbilityQuery(int userId, string ability, BouncerModel? model, bool allowed)
    {
        var query = ForAuthority(userId, allowed);

        if (model is null || model.OwnerUserId != userId)
            query = query.Where(a => !a.OnlyOwned);

        // constrainToSimpleAbility()
        if (model is null)
            return query.Where(a =>
                (a.Name == ability && a.EntityType == null) ||
                (a.Name == "*" && (a.EntityType == null || a.EntityType == "*")));

        // byName() non-strict, then forModel() non-strict.
        var names = ability == "*" ? new[] { "*" } : new[] { ability, "*" };
        query = query.Where(a => names.Contains(a.Name));

        if (model.Type == "*")
            return query.Where(a => a.EntityType == "*");

        return model.Id is { } id
            ? query.Where(a => a.EntityType == "*" || (a.EntityType == model.Type && (a.EntityId == null || a.EntityId == id)))
            : query.Where(a => a.EntityType == "*" || (a.EntityType == model.Type && a.EntityId == null));
    }

    /// Queries\Abilities::forAuthority().
    private IQueryable<Ability> ForAuthority(int userId, bool allowed)
    {
        var forbidden = !allowed;
        var scope = context.BouncerScope;

        return db.Abilities.Where(a =>
            // Through a role the user holds.
            db.Roles.Any(r =>
                (r.Scope == null || r.Scope == scope) &&
                db.Permissions.Any(p =>
                    p.EntityId == r.Id && p.AbilityId == a.Id && p.Forbidden == forbidden &&
                    p.EntityType == RoleType && (p.Scope == null || p.Scope == scope)) &&
                db.AssignedRoles.Any(ar =>
                    ar.RoleId == r.Id && ar.EntityType == UserType && ar.EntityId == userId &&
                    (ar.Scope == null || ar.Scope == scope)))
            // Granted to the user directly.
            || ((a.Scope == null || a.Scope == scope) && db.Permissions.Any(p =>
                    p.EntityId == userId && p.AbilityId == a.Id && p.Forbidden == forbidden &&
                    p.EntityType == UserType && (p.Scope == null || p.Scope == scope)))
            // Granted to everyone.
            || db.Permissions.Any(p =>
                    p.AbilityId == a.Id && p.Forbidden == forbidden && p.EntityId == null &&
                    (p.Scope == null || p.Scope == scope)));
    }

    /// Bouncer::sync($user)->roles($names): the user's roles in the current scope become
    /// exactly the named ones that exist. Missing roles are not created (getRoleKeys()).
    public Task SyncRolesAsync(int userId, params string[] roleNames)
        => SyncRolesInAsync(context.BouncerScope, userId, roleNames);

    /// The same inside another company: Bouncer::scope()->onceTo($scope, ...).
    public async Task SyncRolesInAsync(int? scope, int userId, params string[] roleNames)
    {
        var wanted = await db.Roles
            .Where(r => roleNames.Contains(r.Name) && (r.Scope == null || r.Scope == scope))
            .Select(r => r.Id)
            .ToListAsync();

        var assigned = db.AssignedRoles.Where(ar =>
            ar.EntityType == UserType && ar.EntityId == userId && (ar.Scope == null || ar.Scope == scope));
        var current = await assigned.Select(ar => ar.RoleId).ToListAsync();

        var detach = current.Except(wanted).ToList();
        if (detach.Count > 0)
            await assigned.Where(ar => detach.Contains(ar.RoleId)).ExecuteDeleteAsync();

        foreach (var roleId in wanted.Except(current))
            db.AssignedRoles.Add(new AssignedRole { RoleId = roleId, EntityId = userId, EntityType = UserType, Scope = scope });
        await db.SaveChangesAsync();
    }
}

/// The role half of Bouncer InvoiceShelf's role editor needs: TenantScope on roles,
/// getAbilities(), RoleGrantWriter::sync() (allow / disallow) and the detach on delete.
public class BouncerRoles(ApplicationDbContext db, CompanyContext context)
{
    /// BouncerDefaultScope::applyToQuery(): the row's scope or unscoped; no filter at all
    /// when the request has no scope.
    private int? Scope => context.BouncerScope;

    /// Role::query() under TenantScope.
    public IQueryable<Role> Roles()
    {
        var scope = Scope;
        return db.Roles.Where(r => scope == null || r.Scope == null || r.Scope == scope);
    }

    /// Clipboard::getAbilities($role): abilities the role was allowed directly, plus those
    /// allowed to everyone, all in the request's scope. A role holds no roles, so Bouncer's
    /// role branch never matches here.
    public Task<List<Ability>> AbilitiesOfAsync(Role role)
    {
        var scope = Scope;
        return db.Abilities
            .Where(a => scope == null || a.Scope == null || a.Scope == scope)
            .Where(a =>
                db.Permissions.Any(p =>
                    p.EntityId == role.Id && p.EntityType == Bouncer.RoleType && p.AbilityId == a.Id && !p.Forbidden &&
                    (scope == null || p.Scope == null || p.Scope == scope))
                || db.Permissions.Any(p =>
                    p.EntityId == null && p.AbilityId == a.Id && !p.Forbidden &&
                    (scope == null || p.Scope == null || p.Scope == scope)))
            .OrderBy(a => a.Id)
            .ToListAsync();
    }

    /// RoleGrantWriter::sync(): the role ends up allowed exactly the catalog entries named,
    /// every other catalog entry disallowed; names outside the catalog are left alone.
    /// Writes happen in the role's own scope; like Bouncer, abilities are found or created
    /// for revocations too, so a synced company holds a row for every catalog entry.
    public Task SyncGrantsAsync(Role role, IEnumerable<string> abilities) => WriteGrantsAsync(db, role, abilities.ToHashSet(), revoke: true);

    /// RoleGrantWriter::grantAll(): the whole catalog, revoking nothing (the owner role).
    public static Task GrantAllAsync(ApplicationDbContext db, Role role)
        => WriteGrantsAsync(db, role, AbilityCatalog.Names, revoke: false);

    private static async Task WriteGrantsAsync(ApplicationDbContext db, Role role, IReadOnlySet<string> wanted, bool revoke)
    {
        if (role.Scope is not { } scope)
            throw new InvalidOperationException($"Role [{role.Name}] belongs to no company, so its grants cannot be written.");

        var groups = AbilityCatalog.Entries
            .GroupBy(e => (Grant: wanted.Contains(e.Ability), e.EntityType))
            .Where(g => revoke || g.Key.Grant)
            .OrderBy(g => g.Key.Grant ? 0 : 1);   // every grant before any revoke, catalog order within

        var known = await db.Abilities
            .Where(a => a.EntityId == null && !a.OnlyOwned && (a.Scope == null || a.Scope == scope))
            .OrderBy(a => a.Id)
            .ToListAsync();

        foreach (var group in groups)
        {
            var ids = new List<long>();
            foreach (var (name, entityType) in group)
                ids.Add(await FindOrCreateAsync(db, known, name, entityType, scope));

            var current = db.Permissions.Where(p =>
                p.EntityId == role.Id && p.EntityType == Bouncer.RoleType && !p.Forbidden &&
                ids.Contains(p.AbilityId) && (p.Scope == null || p.Scope == scope));
            if (group.Key.Grant)
            {
                var held = await current.Select(p => p.AbilityId).ToListAsync();
                foreach (var id in ids.Except(held))
                    db.Permissions.Add(new Permission { AbilityId = id, EntityId = role.Id, EntityType = Bouncer.RoleType, Scope = scope });
                await db.SaveChangesAsync();
            }
            else
                await current.ExecuteDeleteAsync();
        }
    }

    /// FindsAndCreatesAbilities: the ability on the whole model class (or a simple one),
    /// created in the scope with Bouncer's generated title when missing.
    private static async Task<long> FindOrCreateAsync(ApplicationDbContext db, List<Ability> known, string name, string? entityType, int scope)
    {
        if (known.FirstOrDefault(a => a.Name == name && a.EntityType == entityType) is { } found)
            return found.Id;

        var now = Timestamp.Now();
        var ability = new Ability { Name = name, EntityType = entityType, Scope = scope, CreatedAt = now, UpdatedAt = now };
        ability.Title = BouncerTitles.Ability(ability);
        db.Abilities.Add(ability);
        await db.SaveChangesAsync();
        known.Add(ability);
        return ability.Id;
    }

    /// IsRole's `deleted` hook: the role's permissions in scope go with it.
    public async Task DeleteAsync(Role role)
    {
        var scope = Scope;
        db.Roles.Remove(role);
        await db.SaveChangesAsync();
        await db.Permissions
            .Where(p => p.EntityId == role.Id && p.EntityType == Bouncer.RoleType &&
                        (scope == null || p.Scope == null || p.Scope == scope))
            .ExecuteDeleteAsync();
    }

    /// User::whereIs($name)->exists(): someone holds a role of that name in scope.
    public Task<bool> InUseAsync(string roleName)
    {
        var scope = Scope;
        return db.AssignedRoles.AnyAsync(ar =>
            ar.EntityType == Bouncer.UserType && db.Users.Any(u => u.Id == ar.EntityId) &&
            (scope == null || ar.Scope == null || ar.Scope == scope) &&
            db.Roles.Any(r => r.Id == ar.RoleId && r.Name == roleName &&
                              (scope == null || r.Scope == null || r.Scope == scope)));
    }
}

/// Bouncer's RoleTitle / AbilityTitle, for the titles it writes on create.
public static class BouncerTitles
{
    public static string Role(string name) => Humanize(name);

    /// AbilityTitle, for the shapes FindsAndCreatesAbilities writes (entity_id is always null).
    public static string Ability(Ability a) => (a.Name, a.EntityType) switch
    {
        ("*", "*") => a.OnlyOwned ? "Manage everything owned" : "All abilities",
        ("*", null) => "All simple abilities",
        (_, null) => Humanize(a.Name),
        (_, "*") when a.OnlyOwned => Humanize(a.Name + " everything owned"),
        ("*", _) => Humanize("manage " + Plural(a.EntityType)),
        (_, "*") => Humanize(a.Name + " everything"),
        _ => Humanize(a.Name + " " + Plural(a.EntityType)),
    };

    // ponytail: Str::plural() reduced to "+s", right for every catalog model alias.
    private static string Plural(string? alias) => alias + "s";

    /// Title::humanize(): spaces to underscores, Str::snake(), dashes and underscores to
    /// spaces, a space before `#`, then ucfirst().
    public static string Humanize(string value)
    {
        value = value.Replace(' ', '_');
        if (value.Length == 0 || !value.All(c => c is >= 'a' and <= 'z'))
        {
            value = System.Text.RegularExpressions.Regex.Replace(UcWords(value), @"\s+", "");
            value = System.Text.RegularExpressions.Regex.Replace(value, "(.)(?=[A-Z])", "$1_").ToLowerInvariant();
        }
        value = System.Text.RegularExpressions.Regex.Replace(value, "(?:-|_)+", " ");
        value = System.Text.RegularExpressions.Regex.Replace(value, "([^ ])(?:#)+", "$1 #");
        return value.Length > 0 && value[0] is >= 'a' and <= 'z' ? char.ToUpperInvariant(value[0]) + value[1..] : value;
    }

    /// PHP's ucwords(): ASCII first letter of each whitespace-separated word.
    private static string UcWords(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if ((i == 0 || " \t\r\n\f\v".Contains(chars[i - 1])) && chars[i] is >= 'a' and <= 'z')
                chars[i] = char.ToUpperInvariant(chars[i]);
        return new string(chars);
    }
}

/// The model an ability is checked against: its morph alias, its key when it exists,
/// and the user id it belongs to when it has one (Bouncer's `user_id` ownership).
public record BouncerModel(string Type, long? Id = null, int? OwnerUserId = null)
{
    public static BouncerModel Of(Company company) => new("company", company.Id);
}
