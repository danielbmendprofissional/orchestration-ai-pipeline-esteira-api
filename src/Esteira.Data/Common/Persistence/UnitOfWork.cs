using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Common.Base;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Esteira.Data.Common.Persistence
{
    public sealed class UnitOfWork : IUnitOfWork
    {
        private readonly EsteiraContext _context;
        private IDbContextTransaction? _transaction;

        public UnitOfWork(EsteiraContext context)
        {
            _context = context;
        }

        public async Task BeginTransactionAsync()
        {
            _transaction = await _context.Database.BeginTransactionAsync();
        }

        public async Task<int> SaveChangesAsync()
        {
            return await SalvarAsync();
        }

        // 23505 (índice único) vira exceção técnica da Application: o handler a traduz no erro da regra (corrida).
        private async Task<int> SalvarAsync()
        {
            try
            {
                return await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
            {
                throw new ViolacaoDeUnicidadeException(pg.ConstraintName, ex);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new ConcorrenciaOtimistaException(ex);
            }
        }

        public async Task CommitAsync()
        {
            await SalvarAsync();

            if (_transaction is null)
                return;

            await _transaction.CommitAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }

        public void DescartarRastreamento() => _context.ChangeTracker.Clear();

        // Solta só as entidades dadas e as mensagens de outbox pendentes que citam o PublicId delas (a publicação delas); o resto do rastreio,
        // inclusive as outras mensagens, fica como está.
        public void Descartar(params object[] entidades)
        {
            foreach (var entidade in entidades)
                _context.Entry(entidade).State = EntityState.Detached;

            var ids = entidades.OfType<EntityBase>().Select(e => e.PublicId.ToString()).ToList();
            foreach (var entrada in _context.ChangeTracker.Entries<MassTransit.EntityFrameworkCoreIntegration.OutboxMessage>()
                         .Where(e => e.State == EntityState.Added && ids.Any(id => e.Entity.Body.Contains(id, StringComparison.OrdinalIgnoreCase))).ToList())
                entrada.State = EntityState.Detached;
        }

        public async Task RollbackAsync()
        {
            if (_transaction is null)
                return;

            await _transaction.RollbackAsync();
            await _transaction.DisposeAsync();
            _transaction = null;
        }
    }
}
