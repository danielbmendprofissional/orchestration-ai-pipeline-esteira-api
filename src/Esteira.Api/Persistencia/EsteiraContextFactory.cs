using Esteira.Data.Common.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Esteira.Api.Persistencia
{
    // Usada só pelo "dotnet ef" e pelo bundle: as migrations precisam do banco, não do resto da API.
    public sealed class EsteiraContextFactory : IDesignTimeDbContextFactory<EsteiraContext>
    {
        public EsteiraContext CreateDbContext(string[] args)
        {
            var configuracao = new ConfigurationBuilder()
                .AddUserSecrets<Program>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            // Na CI não há connection string: o bundle só precisa do modelo para ser gerado.
            var conexao = configuracao.GetConnectionString("PostgresMigrations") ?? "Host=localhost";

            var opcoes = new DbContextOptionsBuilder<EsteiraContext>().UsarPostgres(conexao).Options;
            return new EsteiraContext(opcoes, null!); // eventos de domínio só rodam no SaveChanges
        }
    }
}
