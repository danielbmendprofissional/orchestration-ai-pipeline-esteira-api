using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Data.Fatias;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E1a.1 (spec 12-abertura-por-selecao.md, "Dados" e critério 3): coluna Nome expand-only e `entregaId` do Painel (PostgreSQL real).
    [Trait("Fatia", "E1a")]
    public class EntregaNomeEPainelE1aTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("Migração Entrega_Nome_E1a é expand-only: só adiciona a coluna Entrega.Nome, varchar(80), anulável")]
        public void MigracaoExpandOnly()
        {
            var migracao = (Migration)Activator.CreateInstance(typeof(Esteira.Data.Common.Persistence.EsteiraContext).Assembly.GetTypes()
                .Single(t => t.Name == "Entrega_Nome_E1a" && typeof(Migration).IsAssignableFrom(t)))!;

            var coluna = migracao.UpOperations.Should().ContainSingle().Which.Should().BeOfType<AddColumnOperation>().Subject;
            coluna.Table.Should().Be("Entrega");
            coluna.Name.Should().Be("Nome");
            coluna.IsNullable.Should().BeTrue();
            coluna.MaxLength.Should().Be(80);
        }

        [Fact, DisplayName("No banco: Entrega.Nome é varchar(80) nulo; Entrega antiga fica com nome nulo e a nomeada volta com o nome")]
        public async Task NomeNoBanco()
        {
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand(
                "select data_type || ':' || character_maximum_length || ':' || is_nullable from information_schema.columns where table_schema='esteira' and table_name='Entrega' and column_name='Nome'", conexao);
            (await cmd.ExecuteScalarAsync(Ct)).Should().Be("character varying:80:YES");

            var antiga = await CenarioDeEntrega.CriarAsync(infra, 1, "N1");
            var nomeada = await Abrir(antiga, "Sprint 42", "N2");

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            (await leitura.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == antiga.Entrega.Id, Ct)).Nome.Should().BeNull();
            (await leitura.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == nomeada.Id, Ct)).Nome.Should().Be("Sprint 42");
        }

        [Fact, DisplayName("entregaId: Fatia em Fluxo não Superado (Entrega aberta ou encerrada por conclusão); só a superada volta a Pronta")]
        public async Task EntregaIdDoPainel()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "A1", "A2");
            var encerrada = await Abrir(c, "Velha", "E1");
            var superada = await Abrir(c, "Superada", "S1");

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                await ctx.Database.ExecuteSqlRawAsync("update esteira.\"Entrega\" set \"Situacao\"='encerrada' where \"Id\"={0}", [encerrada.Id], Ct);
                var s = await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(superada.PublicId, Ct);
                s!.Fluxos[0].Superar(long.MaxValue, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var mapa = await new EntregasDasFatiasQuery(leitura).ListarAsync(c.Aplicacao.PublicId, Ct);

            mapa.Should().BeEquivalentTo(new Dictionary<string, Guid>
            {
                ["A1"] = c.Entrega.PublicId, ["A2"] = c.Entrega.PublicId, ["E1"] = encerrada.PublicId,
            });
        }

        [Fact, DisplayName("Entrega concluída (encerrada pela Liberação, Fluxo não superado) segue com a Fatia em Entrega; superada libera")]
        public async Task EncerradaPorConclusaoNaoLibera()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "C0");
            var concluida = await Abrir(c, "Concluida", "C1");
            var superada = await Abrir(c, "Superada", "C2");

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                await ctx.Database.ExecuteSqlRawAsync("update esteira.\"Entrega\" set \"Situacao\"='encerrada' where \"Id\"={0}", [concluida.Id], Ct);
                var s = await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(superada.PublicId, Ct);
                s!.Fluxos[0].Superar(long.MaxValue, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                s.EncerrarSeSuperada().Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var mapa = await new EntregasDasFatiasQuery(leitura).ListarAsync(c.Aplicacao.PublicId, Ct);

            mapa.Should().ContainKey("C1").WhoseValue.Should().Be(concluida.PublicId);
            mapa.Should().NotContainKey("C2");
        }

        [Fact, DisplayName("Outra Aplicação não vê as Entregas desta")]
        public async Task OutraAplicacao()
        {
            var a = await CenarioDeEntrega.CriarAsync(infra, 1, "X1");
            var b = await CenarioDeEntrega.CriarAsync(infra, 1, "X1");

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var mapa = await new EntregasDasFatiasQuery(leitura).ListarAsync(a.Aplicacao.PublicId, Ct);

            mapa["X1"].Should().Be(a.Entrega.PublicId).And.NotBe(b.Entrega.PublicId);
        }

        private async Task<EntregaEntity> Abrir(CenarioDeEntrega c, string nome, params string[] fatias)
        {
            var fluxos = c.Projetos
                .Select(p => new FluxoDaEntrega(p, true, TipoMudanca.Minor, fatias.Select(f => new FatiaDaEntrega(f, true)).ToList())).ToList();
            var entrega = EntregaEntity.Abrir(c.Aplicacao, c.Pessoa, fluxos, CenarioDeEntrega.T0, nome).Value;
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);
            return entrega;
        }
    }
}
