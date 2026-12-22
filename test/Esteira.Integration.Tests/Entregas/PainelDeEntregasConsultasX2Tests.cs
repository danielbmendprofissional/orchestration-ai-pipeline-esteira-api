using System.ComponentModel;
using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.3, critério 13: o número de consultas ao banco não cresce com o volume de Entregas.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasConsultasX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Rota = "/api/v1/entregas/painel";

        private const string Prefixo = "X2-Consultas";

        private readonly InfraestruturaFixture _infra;
        private readonly ContadorDeComandos _contador = new();
        private readonly WebApplicationFactory<Program> _api;

        public PainelDeEntregasConsultasX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:X2", "true");
                b.UseSetting("Features:E1c", "true");
                b.UseSetting("Features:E1b", "true");
                b.ConfigureServices(s => s.ConfigureDbContext<EsteiraReadContext>(o => o.AddInterceptors(_contador)));
            });
        }

        // Aplicação com `quantidade` Entregas; as `bloqueadas` primeiras travam o qa, e a primeira ocupa o hml e o prd.
        private async Task<CenarioDoPainelX2> PopularAsync(int quantidade, int bloqueadas)
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            var agora = DateTime.UtcNow;
            await c.NovasEntregasAsync(quantidade, agora.AddDays(-1), projeto);

            await using var ctx = ContextoDoCadastro.Novo(_infra);
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE esteira.\"EtapaFluxo\" SET \"Estado\" = 'bloqueada', \"CodigoFalha\" = 'gate.bloqueado', \"AtualizadaEm\" = {1} " +
                "WHERE \"Etapa\" = 'qa' AND \"FluxoId\" IN (SELECT f.\"Id\" FROM esteira.\"Fluxo\" f JOIN esteira.\"Entrega\" e ON e.\"Id\" = f.\"EntregaId\" " +
                "WHERE e.\"AplicacaoId\" = {0} ORDER BY f.\"Id\" LIMIT {2})",
                [c.Aplicacao.Id, agora, bloqueadas], TestContext.Current.CancellationToken);
            return c;
        }

        private async Task<(int Consultas, JsonObject Painel)> PedirAsync(CenarioDoPainelX2 c)
        {
            var sessao = await ExcecoesHttp.SessaoAsync(_api, c.Sub, []);
            await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota, sessao); // aquece (compilação do modelo e dos planos)
            _contador.Zerar();
            var r = await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota, sessao);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (_contador.Total, (await ExcecoesHttp.JsonAsync(r)).AsObject());
        }

        [Fact, DisplayName("Critério 13: o painel faz o mesmo número de consultas com 5 e com 500 Entregas")]
        public async Task ConsultasConstantes()
        {
            var pequeno = await PopularAsync(5, bloqueadas: 2);
            var grande = await PopularAsync(500, bloqueadas: 120);

            var (consultasPequeno, painelPequeno) = await PedirAsync(pequeno);
            var (consultasGrande, painelGrande) = await PedirAsync(grande);

            painelPequeno["indicadores"]!["bloqueadasOuComFalha"]!["total"]!.GetValue<int>().Should().Be(2);
            painelGrande["indicadores"]!["bloqueadasOuComFalha"]!["total"]!.GetValue<int>().Should().Be(120);
            painelGrande["indicadores"]!["abertas"]!["total"]!.GetValue<int>().Should().Be(500);
            consultasPequeno.Should().BeGreaterThan(0);
            consultasGrande.Should().Be(consultasPequeno);
        }

        private sealed class ContadorDeComandos : DbCommandInterceptor
        {
            private int _total;

            public int Total => Volatile.Read(ref _total);

            public void Zerar() => Interlocked.Exchange(ref _total, 0);

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _total);
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, Prefixo);
    }
}
