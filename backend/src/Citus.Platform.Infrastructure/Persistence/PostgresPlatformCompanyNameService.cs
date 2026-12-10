using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Runtime;
using Npgsql;

namespace Citus.Platform.Infrastructure.Persistence;

public sealed class PostgresPlatformCompanyNameService(PlatformPostgresConnectionFactory connections) : IPlatformCompanyNameService
{
    public async Task<IReadOnlyList<CompanyNameWorkspace>> ListCompaniesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select c.id, c.entity_number, c.legal_name, c.base_currency_code, c.multi_currency_enabled, c.status,
                   (select count(*)::int from company_memberships m where m.company_id = c.id and m.is_active)
            from companies c order by c.legal_name, c.id;
            """;
        var result = new List<CompanyNameWorkspace>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(CompanyId.Parse(reader.GetString(0)), reader.GetString(1).Trim(), reader.GetString(2),
                reader.GetString(3).Trim(), reader.GetBoolean(4), reader.GetString(5), reader.GetInt32(6)));
        return result;
    }

    public async Task<CompanyNameProfile?> GetForUserAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select c.legal_name, (m.is_owner or m.role = 'owner')
            from companies c
            join company_memberships m on m.company_id = c.id and m.user_id = @actor and m.is_active
            join users u on u.id = m.user_id and u.status = 'active'
            where c.id = @company;
            """;
        command.Parameters.AddWithValue("company", companyId.Value);
        command.Parameters.AddWithValue("actor", userId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new CompanyNameProfile(companyId, reader.GetString(0), reader.GetBoolean(1))
            : null;
    }

    public Task<CompanyNameChangeResult?> RenameAsOwnerAsync(CompanyId companyId, UserId ownerId, string name, CancellationToken cancellationToken) =>
        RenameAsync(companyId, ownerId, name, false, cancellationToken);

    public Task<CompanyNameChangeResult?> RenameAsSysAdminAsync(CompanyId companyId, UserId sysAdminId, string name, CancellationToken cancellationToken) =>
        RenameAsync(companyId, sysAdminId, name, true, cancellationToken);

    private async Task<CompanyNameChangeResult?> RenameAsync(
        CompanyId companyId, UserId actorId, string name, bool sysAdmin, CancellationToken cancellationToken)
    {
        var normalized = CompanyNamePolicy.Normalize(name);
        await using var connection = await connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var authority = connection.CreateCommand())
        {
            authority.Transaction = transaction;
            authority.CommandText = sysAdmin
                ? "select id from sysadmin_accounts where id = @actor and status = 'active' for share;"
                : """
                  select m.user_id from company_memberships m
                  join users u on u.id = m.user_id and u.status = 'active'
                  where m.company_id = @company and m.user_id = @actor and m.is_active
                    and (m.is_owner or m.role = 'owner')
                  for share of m, u;
                  """;
            authority.Parameters.AddWithValue("actor", actorId.Value ?? string.Empty);
            if (!sysAdmin) authority.Parameters.AddWithValue("company", companyId.Value);
            if (await authority.ExecuteScalarAsync(cancellationToken) is null)
                throw new UnauthorizedAccessException("Only the company owner or an active SysAdmin can change the company name.");
        }

        string previous;
        await using (var target = connection.CreateCommand())
        {
            target.Transaction = transaction;
            target.CommandText = "select legal_name, status from companies where id = @company for update;";
            target.Parameters.AddWithValue("company", companyId.Value);
            await using var reader = await target.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            previous = reader.GetString(0);
            if (!sysAdmin && reader.GetString(1) != "active")
                throw new InvalidOperationException("This company is read-only. Contact a SysAdmin to change its name.");
        }
        if (previous == normalized) return new CompanyNameChangeResult(companyId, previous, normalized, false);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                update companies set legal_name = @name, updated_at = now() where id = @company;
                update company_settings
                set profile = jsonb_set(
                    case when profile ? 'CompanyName'
                         then jsonb_set(profile, '{CompanyName}', to_jsonb(@name::text), true)
                         else coalesce(profile, '{}'::jsonb) end,
                    '{companyName}', to_jsonb(@name::text), true),
                    updated_at = now()
                where company_id = @company;
                """;
            update.Parameters.AddWithValue("company", companyId.Value);
            update.Parameters.AddWithValue("name", normalized);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var audit = connection.CreateCommand())
        {
            audit.Transaction = transaction;
            audit.CommandText = """
                insert into audit_logs(id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload, created_at)
                values(gen_random_uuid(), @company, @actor_type, @actor, 'company', @company, 'company_name_changed',
                    jsonb_build_object('previous_name', @previous, 'company_name', @name), now());
                """;
            audit.Parameters.AddWithValue("company", companyId.Value);
            audit.Parameters.AddWithValue("actor_type", sysAdmin ? "sysadmin" : "business_user");
            audit.Parameters.AddWithValue("actor", actorId.Value!);
            audit.Parameters.AddWithValue("previous", previous);
            audit.Parameters.AddWithValue("name", normalized);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new CompanyNameChangeResult(companyId, previous, normalized, true);
    }
}
