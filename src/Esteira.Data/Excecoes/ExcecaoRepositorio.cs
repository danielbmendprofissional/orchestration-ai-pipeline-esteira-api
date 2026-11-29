using Esteira.Application.Excecoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Excecoes
{
    // Escrita (EsteiraContext, com tracking). O SaveChanges é do UnitOfWork, que traduz unicidade e concorrência.
    public sealed class ExcecaoRepositorio(EsteiraContext contexto) : IExcecaoRepositorio
    {
        public async Task AdicionarAsync(ExcecaoEntity excecao, CancellationToken cancellationToken = default)
            => await contexto.Set<ExcecaoEntity>().AddAsync(excecao, cancellationToken);

        public Task<ExcecaoEntity?> ObterAsync(Guid publicId, CancellationToken cancellationToken = default)
            => contexto.Set<ExcecaoEntity>().FirstOrDefaultAsync(e => e.PublicId == publicId, cancellationToken);
    }
}
