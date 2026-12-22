using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using FluentValidation;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Database.Datas.Agent;

namespace OwlAgents.Core.Business.Agent;

// Configuracion del avatar: forma obligatoria, agente y skill opcionales (migs. 122-125).
public sealed class BotBusiness(IAgentDbConnectionFactory factory, BotDatabase db, AgentConfigDatabase agentDb)
{
    public async Task<GetBotsRs> GetAsync(GetBotsRq rq, CancellationToken ct = default)
    {
        await using var conn = await factory.OpenAsync(ct);
        return new GetBotsRs { Bots = await db.ListAsync(conn, ct) };
    }

    public async Task<AddBotRs> AddAsync(AddBotRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name?.Trim();
        await new AddBotRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureReferencesExistAsync(conn, tx, rq.BotShapeTypeID, rq.AgentID, rq.SkillID, ct);
            var id = await db.InsertAsync(conn, tx, rq.Name, rq.AgentID, rq.BotShapeTypeID, rq.SkillID, rq.Color, ct);
            var created = await db.GetByIdAsync(conn, tx, id, ct)
                ?? throw new InvalidOperationException("No se pudo leer el bot creado.");
            await tx.CommitAsync(ct);
            return new AddBotRs { Data = created };
        }
        catch
        {
            if (tx.Connection is not null) await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<UpdateBotRs> UpdateAsync(UpdateBotRq rq, CancellationToken ct = default)
    {
        rq.Name = rq.Name?.Trim();
        await new UpdateBotRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await EnsureReferencesExistAsync(conn, tx, rq.BotShapeTypeID, rq.AgentID, rq.SkillID, ct);
            if (!await db.UpdateAsync(conn, tx, rq.BotID, rq.Name, rq.AgentID, rq.BotShapeTypeID, rq.SkillID, rq.Color, ct))
                throw new InvalidOperationException("El bot especificado no existe.");
            var updated = await db.GetByIdAsync(conn, tx, rq.BotID, ct)
                ?? throw new InvalidOperationException("No se pudo leer el bot actualizado.");
            await tx.CommitAsync(ct);
            return new UpdateBotRs { Data = updated };
        }
        catch
        {
            if (tx.Connection is not null) await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task DeleteAsync(DeleteBotRq rq, CancellationToken ct = default)
    {
        await new DeleteBotRqValidator().ValidateAndThrowAsync(rq, ct);
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await db.DeleteAsync(conn, tx, rq.BotID, ct))
                throw new InvalidOperationException("El bot especificado no existe.");
            await tx.CommitAsync(ct);
        }
        catch
        {
            if (tx.Connection is not null) await tx.RollbackAsync(ct);
            throw;
        }
    }

    private async Task EnsureReferencesExistAsync(DbConnection conn, DbTransaction tx,
        int shapeId, int? agentId, int? skillId, CancellationToken ct)
    {
        if (!await db.ShapeExistsAsync(conn, tx, shapeId, ct))
            throw new InvalidOperationException($"La forma de bot {shapeId} no existe.");
        if (agentId is int agent && !await agentDb.AgentExistsAsync(conn, tx, agent, ct))
            throw new InvalidOperationException($"El agente {agent} no existe.");
        if (skillId is int skill && !await db.SkillExistsAsync(conn, tx, skill, ct))
            throw new InvalidOperationException($"La skill {skill} no existe.");
    }
}
