using Esteira.Application.Interfaces.Observabilidade;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Prometheus;

namespace Esteira.Messaging
{
    // O1: a cada Observabilidade:IntervaloDaColetaSegundos (padrão 30) publica no /metrics o trabalho parado. Cada pod publica o
    // mesmo número (o banco é um só). Uma coleta que falha mantém o último valor, avisa e conta: nunca derruba o host.
    public sealed class ColetaDeMetricasService : BackgroundService
    {
        private const int IntervaloPadraoSegundos = 30;

        private readonly IServiceScopeFactory _escopos;
        private readonly ILogger<ColetaDeMetricasService> _log;
        private readonly TimeSpan _intervalo;
        private readonly Gauge _acoes;
        private readonly Gauge _acaoMaisAntiga;
        private readonly Gauge _outbox;
        private readonly Gauge _outboxMaisAntiga;
        private readonly Counter _falhas;

        public ColetaDeMetricasService(
            IServiceScopeFactory escopos, CollectorRegistry registro, IConfiguration configuracao, ILogger<ColetaDeMetricasService> log)
        {
            _escopos = escopos;
            _log = log;

            var segundos = int.TryParse(configuracao["Observabilidade:IntervaloDaColetaSegundos"], out var valor) && valor > 0
                ? valor
                : IntervaloPadraoSegundos;
            // Teto de um dia: valores enormes estouram o Task.Delay fora do try e derrubam o host.
            _intervalo = TimeSpan.FromSeconds(Math.Min(segundos, 86_400));

            var metricas = Metrics.WithCustomRegistry(registro);
            _acoes = Medida(metricas, "esteira_acoes_bot_pendentes", "Ações do bot pedidas ou executando.");
            _acaoMaisAntiga = Medida(metricas, "esteira_acao_bot_pendente_mais_antiga_segundos", "Idade da Ação do bot pendente mais antiga.");
            _outbox = Medida(metricas, "esteira_outbox_pendente", "Mensagens no outbox.");
            _outboxMaisAntiga = Medida(metricas, "esteira_outbox_mais_antiga_segundos", "Idade da mensagem mais antiga do outbox.");
            _falhas = metricas.CreateCounter("esteira_coleta_falhas_total", "Coletas de pendências que falharam.");
        }

        // Fora do /metrics até a primeira coleta que dá certo: um zero antes dela diria que não há nada parado.
        private static Gauge Medida(IMetricFactory metricas, string nome, string ajuda)
            => metricas.CreateGauge(nome, ajuda, new GaugeConfiguration { SuppressInitialValue = true });

        public async Task ColetarAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var escopo = _escopos.CreateScope();
                var pendencias = await escopo.ServiceProvider.GetRequiredService<IPendenciasQuery>().ObterAsync(cancellationToken);
                var agora = DateTime.UtcNow;

                _acoes.Set(pendencias.AcoesBot);
                _acaoMaisAntiga.Set(Idade(agora, pendencias.AcaoBotMaisAntiga));
                _outbox.Set(pendencias.Outbox);
                _outboxMaisAntiga.Set(Idade(agora, pendencias.OutboxMaisAntiga));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _falhas.Inc();
                // Só o tipo: a mensagem de erro de conexão pode trazer dado do ambiente.
                _log.LogWarning("A coleta das pendências falhou ({Tipo}); segue na próxima.", ex.GetType().Name);
            }
        }

        private static double Idade(DateTime agora, DateTime? desde)
            => desde is null ? 0 : Math.Max(0, (agora - desde.Value).TotalSeconds);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // A primeira coleta não segura a partida do host.
            await Task.Yield();

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    await ColetarAsync(stoppingToken);
                    await Task.Delay(_intervalo, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }
    }
}
