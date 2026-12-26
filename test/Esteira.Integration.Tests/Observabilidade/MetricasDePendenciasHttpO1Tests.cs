using System.Globalization;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prometheus;

namespace Esteira.Integration.Tests.Observabilidade
{
    public sealed record MensagemParadaO1(int Numero);

    // Critérios 4 e 5 da O1: Ações do bot e outbox pendentes no /metrics.
    [Trait("Fatia", "O1")]
    public sealed class MetricasDePendenciasHttpO1Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static async Task<Dictionary<string, double>> MetricasAsync(HttpClient cliente)
        {
            var texto = await cliente.GetStringAsync("/metrics", Ct);
            return texto.Split('\n')
                .Where(l => l.StartsWith("esteira_", StringComparison.Ordinal))
                .Select(l => l.Split(' '))
                .ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
        }

        private static async Task<Dictionary<string, double>> EsperarAsync(HttpClient cliente, Func<Dictionary<string, double>, bool> pronta)
        {
            var limite = DateTime.UtcNow.AddSeconds(60);
            while (true)
            {
                var metricas = await MetricasAsync(cliente);
                if (pronta(metricas) || DateTime.UtcNow > limite)
                    return metricas;
                await Task.Delay(200, Ct);
            }
        }

        [Fact]
        public async Task Metrics_publica_quantidade_e_idade_das_Acoes_do_bot_e_do_outbox_pendentes()
        {
            // Banco só deste teste, sem entrega do outbox e com registry próprio: nenhum outro host mexe nas medidas.
            var proprio = await infra.ComBancoProprioAsync();
            var registro = Metrics.NewCustomRegistry();
            using var api = new ApiEmAmbiente(proprio, "Staging", portaHttps: null).WithWebHostBuilder(b =>
            {
                b.UseSetting("Observabilidade:IntervaloDaColetaSegundos", "1");
                b.ConfigureTestServices(s =>
                {
                    s.SemEntregaDoOutbox();
                    s.AddSingleton(registro);
                });
            });
            var cliente = api.CreateClient();

            var vazias = await EsperarAsync(cliente, m => m.ContainsKey("esteira_outbox_mais_antiga_segundos"));
            vazias.Should().Contain("esteira_acoes_bot_pendentes", 0)
                .And.Contain("esteira_acao_bot_pendente_mais_antiga_segundos", 0)
                .And.Contain("esteira_outbox_pendente", 0)
                .And.Contain("esteira_outbox_mais_antiga_segundos", 0)
                .And.Contain("esteira_coleta_falhas_total", 0);

            var agora = DateTime.UtcNow;
            await using (var ctx = ContextoDoCadastro.Novo(proprio))
            {
                var app = AplicacaoEntity.Criar("App", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
                ctx.Add(app);
                await ctx.SaveChangesAsync(Ct);
                var projeto = ProjetoEntity.Criar(app.Id, ContextoDoCadastro.IdUnico(), "g/p", "p", Stack.Dotnet);
                var pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", agora);
                ctx.AddRange(projeto, pessoa);
                await ctx.SaveChangesAsync(Ct);

                AcaoBotEntity Acao(int tentativa, int segundosAtras)
                    => AcaoBotEntity.Criar(app.Id, "o1", projeto.Id, 42, TipoAcaoBot.Aprovar, tentativa, null, pessoa.Id, null,
                        agora.AddSeconds(-segundosAtras)).Value;

                var pedida = Acao(1, 60);
                var executando = Acao(2, 600);
                executando.Iniciar(agora);
                var confirmada = Acao(3, 5000);
                confirmada.Iniciar(agora);
                confirmada.Confirmar(agora);
                ctx.AddRange(pedida, executando, confirmada);
                await ctx.SaveChangesAsync(Ct);
            }

            await using (var escopo = api.Services.CreateAsyncScope())
            {
                var publicador = escopo.ServiceProvider.GetRequiredService<IPublishEndpoint>();
                var ctx = escopo.ServiceProvider.GetRequiredService<EsteiraContext>();
                await publicador.Publish(new MensagemParadaO1(1), Ct);
                await publicador.Publish(new MensagemParadaO1(2), Ct);
                await ctx.SaveChangesAsync(Ct);
                await ctx.Database.ExecuteSqlRawAsync(
                    "UPDATE esteira.\"OutboxMessage\" SET \"SentTime\" = \"SentTime\" - interval '300 seconds' "
                    + "WHERE \"SequenceNumber\" = (SELECT min(\"SequenceNumber\") FROM esteira.\"OutboxMessage\")", Ct);
            }

            var cheias = await EsperarAsync(cliente, m => m["esteira_acoes_bot_pendentes"] == 2 && m["esteira_outbox_mais_antiga_segundos"] >= 300);

            cheias["esteira_acoes_bot_pendentes"].Should().Be(2);
            cheias["esteira_acao_bot_pendente_mais_antiga_segundos"].Should().BeInRange(600, 700);
            cheias["esteira_outbox_pendente"].Should().Be(2);
            cheias["esteira_outbox_mais_antiga_segundos"].Should().BeInRange(300, 400);
        }
    }
}
