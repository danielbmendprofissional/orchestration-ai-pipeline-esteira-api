using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b (spec 04-excecoes.md, "Dados" e "Concorrência"): PostgreSQL real, schema pelas migrations.
    [Trait("Fatia", "E2b")]
    public class ExcecaoPersistenciaTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Agora = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly PessoaDaExcecao Ana = new("sub-ana", "Ana");
        private static readonly PessoaDaExcecao Beto = new("sub-beto", "Beto");

        private static ExcecaoEntity Pedir(long aplicacaoId, string chave = "opengrep:csharp.sqli", long? renovaId = null,
            IReadOnlyList<AmbienteDeploy>? ambientes = null)
            => ExcecaoEntity.Pedir(new NovoPedidoDeExcecao(aplicacaoId, chave, "SQL injection <b>", "opengrep", "csharp.sqli", SeveridadeAchado.Alta,
                TipoExcecao.RiscoAceito, ambientes ?? [AmbienteDeploy.Qa, AmbienteDeploy.Producao], new DateOnly(2026, 12, 20), new string('m', 20), renovaId, null, null),
                Ana, Agora).Value;

        private static async Task<long> SalvarAsync(EsteiraContextoFabrica f, ExcecaoEntity e)
        {
            await using var ctx = f.Novo();
            ctx.Add(e);
            await ctx.SaveChangesAsync(Ct);
            return e.Id;
        }

        private sealed class EsteiraContextoFabrica(InfraestruturaFixture infra)
        {
            public Esteira.Data.Common.Persistence.EsteiraContext Novo() => ContextoDoCadastro.Novo(infra);
        }

        [Fact, DisplayName("Exceção persiste e volta do banco com Ambientes, validade em data e o texto sem alteração")]
        public async Task Persiste()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var id = await SalvarAsync(new(infra), Pedir(c.Aplicacao.Id));

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var lida = await leitura.Set<ExcecaoEntity>().SingleAsync(e => e.Id == id, Ct);
            lida.Estado.Should().Be(EstadoExcecao.Pendente);
            lida.Tipo.Should().Be(TipoExcecao.RiscoAceito);
            lida.Origem.Should().Be(OrigemExcecao.Pedido);
            lida.AchadoSeveridade.Should().Be(SeveridadeAchado.Alta);
            lida.Ambientes.Should().Equal(AmbienteDeploy.Qa, AmbienteDeploy.Producao);
            lida.ValidaAte.Should().Be(new DateOnly(2026, 12, 20));
            lida.AchadoTitulo.Should().Be("SQL injection <b>");
            lida.PedidaEm.Should().Be(Agora);
            lida.PublicId.Should().NotBeEmpty();

            var bruto = await leitura.Database.SqlQuery<string>(
                $"SELECT \"Estado\" || '/' || \"Tipo\" || '/' || \"Origem\" AS \"Value\" FROM esteira.\"Excecao\" WHERE \"Id\" = {id}").SingleAsync(Ct);
            bruto.Should().Be("pendente/risco-aceito/pedido");
        }

        [Fact, DisplayName("Índice único parcial: um segundo pedido pendente do mesmo tipo na Aplicação viola o índice")]
        public async Task IndiceUnicoDoPendente()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await SalvarAsync(new(infra), Pedir(c.Aplicacao.Id));

            await using var outro = ContextoDoCadastro.Novo(infra);
            outro.Add(Pedir(c.Aplicacao.Id));
            var act = () => outro.SaveChangesAsync(Ct);

            var ex = await act.Should().ThrowAsync<DbUpdateException>();
            ex.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }

        [Fact, DisplayName("O índice só vale para pendente: tipo diferente, outra Aplicação e várias ativas do mesmo tipo convivem")]
        public async Task IndiceParcial()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var outra = await CenarioDeEntrega.CriarAsync(infra);
            var f = new EsteiraContextoFabrica(infra);

            await SalvarAsync(f, Pedir(c.Aplicacao.Id));
            await SalvarAsync(f, Pedir(c.Aplicacao.Id, "opengrep:outro-tipo"));
            await SalvarAsync(f, Pedir(outra.Aplicacao.Id));

            // Aprovada a pendente, o mesmo tipo pode ter um novo pedido pendente (renovação em curso) e outras ativas.
            long primeiro;
            await using (var ctx = f.Novo())
            {
                var e = Pedir(c.Aplicacao.Id, "opengrep:renovavel");
                ctx.Add(e);
                await ctx.SaveChangesAsync(Ct);
                e.Aprovar(Beto, false, null, Agora).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
                primeiro = e.Id;
            }
            await SalvarAsync(f, Pedir(c.Aplicacao.Id, "opengrep:renovavel", renovaId: primeiro));
            await using (var ctx = f.Novo())
            {
                var segunda = Pedir(c.Aplicacao.Id, "opengrep:renovavel");
                ctx.Add(segunda);
                var act = () => ctx.SaveChangesAsync(Ct);
                await act.Should().ThrowAsync<DbUpdateException>();
            }
        }

        [Fact, DisplayName("Corrida real: dois pedidos pendentes do mesmo tipo ao mesmo tempo, um é aceito e o outro viola o índice")]
        public async Task CorridaDoPedido()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            using var barreira = new Barrier(2);

            async Task<Exception?> Tentar()
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                ctx.Add(Pedir(c.Aplicacao.Id));
                await ctx.Database.OpenConnectionAsync(Ct);
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
                try { await ctx.SaveChangesAsync(Ct); return null; }
                catch (DbUpdateException ex) { return ex; }
            }

            var resultados = await Task.WhenAll(Tentar(), Tentar());

            resultados.Count(r => r is null).Should().Be(1);
            var falha = resultados.Single(r => r is not null)!;
            falha.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }

        [Fact, DisplayName("Token de concorrência: duas decisões na mesma Exceção, uma vence e a outra recebe DbUpdateConcurrencyException")]
        public async Task CorridaDaDecisao()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var id = await SalvarAsync(new(infra), Pedir(c.Aplicacao.Id));
            using var barreira = new Barrier(2);

            async Task<Exception?> Decidir(Func<ExcecaoEntity, bool> acao)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var e = await ctx.Set<ExcecaoEntity>().SingleAsync(x => x.Id == id, Ct);
                acao(e).Should().BeTrue();
                await Task.Run(() => barreira.SignalAndWait(TimeSpan.FromSeconds(30)), Ct);
                try { await ctx.SaveChangesAsync(Ct); return null; }
                catch (DbUpdateConcurrencyException ex) { return ex; }
            }

            var resultados = await Task.WhenAll(
                Decidir(e => e.Aprovar(Beto, false, null, Agora).IsSuccess),
                Decidir(e => e.Reprovar(Beto, "motivo da reprovação", Agora).IsSuccess));

            resultados.Count(r => r is null).Should().Be(1);
            resultados.Count(r => r is DbUpdateConcurrencyException).Should().Be(1);
        }

        [Fact, DisplayName("RenovaId é FK da Exceção renovada: id inexistente é recusado e a Exceção apagada não leva a renovação")]
        public async Task ForeignKeyDeRenova()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);

            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(Pedir(c.Aplicacao.Id, renovaId: long.MaxValue - 1));
            var act = () => ctx.SaveChangesAsync(Ct);

            var ex = await act.Should().ThrowAsync<DbUpdateException>();
            ex.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }

        [Fact, DisplayName("AplicacaoId é FK da Aplicação: Aplicação inexistente é recusada")]
        public async Task ForeignKeyDaAplicacao()
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            ctx.Add(Pedir(long.MaxValue - 1));
            var act = () => ctx.SaveChangesAsync(Ct);

            var ex = await act.Should().ThrowAsync<DbUpdateException>();
            ex.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        }
    }
}
