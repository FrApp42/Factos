using Factos.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Factos.Domain;

/// Deletes some rows and everything that depends on them, the way upstream's data purgers
/// do by hand: rows are found by following the model's foreign keys from the roots, then
/// deleted dependents first. Run it inside the caller's transaction.
public static class Purge
{
    /// `roots` gives, per table, the SQL condition selecting its root rows (or null);
    /// its second argument quotes a column.
    public static async Task DeleteAsync(ApplicationDbContext db, Func<IEntityType, Func<IProperty, string>, string?> roots)
    {
        var sql = db.GetService<ISqlGenerationHelper>();
        string Column(IProperty property) => sql.DelimitIdentifier(property.GetColumnName());
        var tables = InvoiceShelfImport.InDependencyOrder(db.Model.GetEntityTypes()
            .Where(t => !t.IsOwned() && t.GetTableName() is not null && t.FindPrimaryKey()?.Properties is [var pk]
                        && (pk.ClrType == typeof(int) || pk.ClrType == typeof(long)))
            .ToList());

        await db.Database.OpenConnectionAsync();
        var doomed = new Dictionary<IEntityType, List<long>>();
        foreach (var table in tables)
        {
            var conditions = new List<string>();
            if (roots(table, Column) is { } root)
                conditions.Add(root);
            foreach (var fk in table.GetForeignKeys())
                if (fk.PrincipalEntityType != table && doomed.TryGetValue(fk.PrincipalEntityType, out var principal) && principal.Count > 0)
                    conditions.AddRange(principal.Chunk(500).Select(chunk => $"{Column(fk.Properties[0])} IN ({string.Join(",", chunk)})"));
            if (conditions.Count == 0)
                continue;

            // Read through the driver: key columns are int or bigint depending on the table and provider.
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = $"SELECT {Column(table.FindPrimaryKey()!.Properties[0])} FROM {sql.DelimitIdentifier(table.GetTableName()!)} WHERE {string.Join(" OR ", conditions)}";
            var ids = doomed[table] = [];
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ids.Add(Convert.ToInt64(reader.GetValue(0)));
        }

        foreach (var table in Enumerable.Reverse(tables))
            if (doomed.TryGetValue(table, out var ids))
                foreach (var chunk in ids.Chunk(500))
                    await db.Database.ExecuteSqlRawAsync(
                        $"DELETE FROM {sql.DelimitIdentifier(table.GetTableName()!)} WHERE {Column(table.FindPrimaryKey()!.Properties[0])} IN ({string.Join(",", chunk)})");
    }
}
