using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Excecoes;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.2 (spec 04-excecoes.md, critérios 6 e 7): IExcecoesVigentesQuery com PostgreSQL real, por data, Ambiente e estado.
    [Trait("Fatia", "E2b")]
    public class ExcecoesVigentesQueryTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Pedido = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateOnly Validade = new(2026, 12, 20);
        private static readonly PessoaDaExcecao Ana = new("sub-ana", "Ana");
        private static readonly PessoaDaExcecao Beto = new("sub-beto", "Beto");

        private sealed class Relogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora);
        }

        private static ExcecaoEntity Pedir(long aplicacaoId, string chave, params AmbienteDeploy[] ambientes)
            => ExcecaoEntity.Pedir(new NovoPedidoDeExcecao(aplicacaoId, chave, "titulo", "opengrep", "regra", SeveridadeAchado.Alta,
                TipoExcecao.RiscoAceito, ambientes.Length == 0 ? [AmbienteDeploy.Qa] : ambientes, Validade, new string('m', 20), null, null, null),
                Ana, Pedido).Value;

        private async Task GravarAsync(long aplicacaoId, string chave, Action<ExcecaoEntity>? decidir, params AmbienteDeploy[] ambientes)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var e = Pedir(aplicacaoId, chave, ambientes);
            ctx.Add(e);
            await ctx.SaveChangesAsync(Ct);
            if (decidir is not null)
            {
                decidir(e);
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private static void Aprovar(ExcecaoEntity e) => e.Aprovar(Beto, false, null, Pedido).IsSuccess.Should().BeTrue();

        private async Task<IReadOnlySet<string>> ConsultarAsync(long aplicacaoId, AmbienteDeploy ambiente, DateTime hoje)
        {
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            return await new ExcecoesVigentesQuery(leitura, new Relogio(hoje)).ObterChavesCobertasAsync(aplicacaoId, ambiente, Ct);
        }

        [Fact, DisplayName("6: ativa, dentro da validade e no Ambiente escolhido -> a ChaveDoTipo é coberta; até o último dia (inclusive)")]
        public async Task AtivaCobre()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await GravarAsync(c.Aplicacao.Id, "opengrep:a", Aprovar, AmbienteDeploy.Qa, AmbienteDeploy.Hml);

            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Qa, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))).Should().BeEquivalentTo(["opengrep:a"]);
            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Hml, new DateTime(2026, 12, 20, 23, 59, 0, DateTimeKind.Utc))).Should().BeEquivalentTo(["opengrep:a"]);
        }

        [Fact, DisplayName("7: vencida (um dia depois da validade) não cobre")]
        public async Task VencidaNaoCobre()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await GravarAsync(c.Aplicacao.Id, "opengrep:a", Aprovar, AmbienteDeploy.Qa);

            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Qa, new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc))).Should().BeEmpty();
        }

        [Fact, DisplayName("7: Ambiente fora dos escolhidos não cobre (ativa só em qa não cobre hml nem production)")]
        public async Task AmbienteForaNaoCobre()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await GravarAsync(c.Aplicacao.Id, "opengrep:a", Aprovar, AmbienteDeploy.Qa);
            var hoje = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Hml, hoje)).Should().BeEmpty();
            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Producao, hoje)).Should().BeEmpty();
        }

        [Fact, DisplayName("7: pendente, reprovada, revogada e cancelada não cobrem")]
        public async Task EstadosQueNaoCobrem()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await GravarAsync(c.Aplicacao.Id, "opengrep:pendente", null);
            await GravarAsync(c.Aplicacao.Id, "opengrep:reprovada", e => e.Reprovar(Beto, new string('r', 10), Pedido).IsSuccess.Should().BeTrue());
            await GravarAsync(c.Aplicacao.Id, "opengrep:revogada", e =>
            {
                Aprovar(e);
                e.Revogar(Beto, new string('r', 10), Pedido).IsSuccess.Should().BeTrue();
            });
            await GravarAsync(c.Aplicacao.Id, "opengrep:cancelada", e => e.Cancelar(Ana, Pedido).IsSuccess.Should().BeTrue());
            await GravarAsync(c.Aplicacao.Id, "opengrep:ativa", Aprovar);

            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Qa, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))).Should().BeEquivalentTo(["opengrep:ativa"]);
        }

        [Fact, DisplayName("Escopo da Aplicação: a Exceção de outra Aplicação nunca cobre; várias ativas formam a união")]
        public async Task EscopoEUniao()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var outra = await CenarioDeEntrega.CriarAsync(infra);
            await GravarAsync(c.Aplicacao.Id, "opengrep:a", Aprovar, AmbienteDeploy.Qa);
            await GravarAsync(c.Aplicacao.Id, "opengrep:b", Aprovar, AmbienteDeploy.Qa, AmbienteDeploy.Producao);
            await GravarAsync(outra.Aplicacao.Id, "opengrep:de-outra", Aprovar, AmbienteDeploy.Qa);
            var hoje = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Qa, hoje)).Should().BeEquivalentTo(["opengrep:a", "opengrep:b"]);
            (await ConsultarAsync(c.Aplicacao.Id, AmbienteDeploy.Producao, hoje)).Should().BeEquivalentTo(["opengrep:b"]);
            (await ConsultarAsync(outra.Aplicacao.Id, AmbienteDeploy.Qa, hoje)).Should().BeEquivalentTo(["opengrep:de-outra"]);
        }
    }
}
