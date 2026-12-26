using AwesomeAssertions;
using Esteira.Application.Interfaces.Observabilidade;
using Esteira.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Prometheus;

namespace Esteira.Application.Tests.Observabilidade
{
    // Critério 6 da O1: coleta que falha não derruba a API, registra Warning e conta.
    [Trait("Fatia", "O1")]
    public sealed class ColetaDeMetricasServiceO1Tests
    {
        private readonly IPendenciasQuery _pendencias = Substitute.For<IPendenciasQuery>();
        private readonly FakeLogger<ColetaDeMetricasService> _log = new();
        private readonly CollectorRegistry _registro = Metrics.NewCustomRegistry();

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private ColetaDeMetricasService Servico()
        {
            var escopos = new ServiceCollection().AddScoped(_ => _pendencias).BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();
            var configuracao = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["Observabilidade:IntervaloDaColetaSegundos"] = "1" })
                .Build();

            return new ColetaDeMetricasService(escopos, _registro, configuracao, _log);
        }

        private async Task<string> MetricasAsync()
        {
            using var saida = new MemoryStream();
            await _registro.CollectAndExportAsTextAsync(saida, Ct);
            return System.Text.Encoding.UTF8.GetString(saida.ToArray());
        }

        [Fact]
        public async Task Falha_na_coleta_registra_Warning_sem_a_mensagem_do_erro_e_soma_no_contador()
        {
            _pendencias.ObterAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("Password=segredo"));
            var servico = Servico();

            await servico.ColetarAsync(Ct);
            await servico.ColetarAsync(Ct);

            (await MetricasAsync()).Should().Contain("\nesteira_coleta_falhas_total 2\n");
            _log.Collector.GetSnapshot().Should().HaveCount(2)
                .And.OnlyContain(r => r.Level == LogLevel.Warning && !r.Message.Contains("segredo") && r.Exception == null);
        }

        [Fact]
        public async Task Antes_da_primeira_coleta_que_da_certo_as_medidas_nao_sao_publicadas()
        {
            _pendencias.ObterAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException());

            await Servico().ColetarAsync(Ct);

            var metricas = await MetricasAsync();
            metricas.Should().NotContain("\nesteira_acoes_bot_pendentes ").And.NotContain("\nesteira_outbox_pendente ");
        }

        [Fact]
        public async Task O_servico_continua_no_ar_depois_da_falha_e_volta_a_coletar()
        {
            var chamadas = 0;
            var recuperou = new TaskCompletionSource();
            _pendencias.ObterAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                if (Interlocked.Increment(ref chamadas) == 1)
                    throw new InvalidOperationException();
                if (chamadas == 3)
                    recuperou.TrySetResult();
                return Task.FromResult(new Pendencias(3, null, 0, null));
            });
            var servico = Servico();

            await servico.StartAsync(Ct);
            await recuperou.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var executando = !servico.ExecuteTask.IsCompleted;
            await servico.StopAsync(Ct);

            executando.Should().BeTrue();
            var metricas = await MetricasAsync();
            metricas.Should().Contain("\nesteira_coleta_falhas_total 1\n").And.Contain("\nesteira_acoes_bot_pendentes 3\n");
        }
    }
}
