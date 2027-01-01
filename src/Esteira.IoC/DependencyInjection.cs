using Esteira.Application.Interfaces.Observabilidade;
using Esteira.Data.Observabilidade;
using FluentValidation;
using Esteira.Application.Behavios;
using Esteira.Application.Common.Events;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Data.Fatias;
using Esteira.Data.Aplicacoes;
using Esteira.Application.Interfaces.Cache;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Data.Common.Events;
using Esteira.Data.Common.Persistence;
using Esteira.Infra.Cache;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esteira.IoC
{
    public static class DependencyInjection
    {
        public static void AddDependencyInjection(this IServiceCollection services)
        {
            services.AddMemoryCache();
            services.AddSingleton<ICacheService, MemoryCacheService>();
            services.AddScoped<IUnitOfWork, UnitOfWork>();
            services.AddScoped<IDomainEventDispatcher, DomainEventDispatcher>();
            services.TryAddSingleton(TimeProvider.System);
            services.AddScoped<IAuditoria, AuditoriaEf>();
            services.AddScoped<IAcessoAplicacaoQuery, AcessoAplicacaoQuery>();
            services.AddScoped<IAutorizacaoAplicacao, AutorizacaoAplicacao>();
            services.AddScoped<IPessoaRepositorio, PessoaRepositorio>();
            services.AddScoped<IRegistradorDePessoa, RegistradorDePessoa>();
            services.AddScoped<IAplicacaoRepositorio, AplicacaoRepositorio>();
            services.AddScoped<IAplicacaoQuery, AplicacaoQuery>();
            services.AddScoped<IPainelAplicacaoQuery, PainelAplicacaoQuery>();
            services.AddScoped<IProjetoRepositorio, ProjetoRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IEntregaRepositorio, Esteira.Data.Entregas.EntregaRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IReservaDeFatias, Esteira.Data.Entregas.ReservaDeFatias>();
            services.AddScoped<Esteira.Domain.Entregas.IPedidoDeHotfixRepositorio, Esteira.Data.Entregas.PedidoDeHotfixRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Hotfixes.IPedidosDeHotfixQuery, Esteira.Data.Entregas.PedidosDeHotfixQuery>();
            services.AddScoped<Esteira.Domain.Entregas.IOcupacaoAmbienteRepositorio, Esteira.Data.Entregas.OcupacaoAmbienteRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IFilaAmbienteRepositorio, Esteira.Data.Entregas.FilaAmbienteRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IDeployRepositorio, Esteira.Data.Entregas.DeployRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IConsultasDaOrquestracao, Esteira.Data.Entregas.ConsultasDaOrquestracao>();
            services.AddScoped<Esteira.Application.Entregas.Pipeline.IProjetoDaPipelineQuery, Esteira.Data.Entregas.ProjetoDaPipelineQuery>();
            services.AddScoped<Esteira.Application.Entregas.Pipeline.PorteiroDaPipeline>();
            // E1.4: passos 3–9 do `esteira-abrir`.
            services.AddScoped<Esteira.Application.Entregas.Pipeline.IAbrirPipeline, Esteira.Application.Entregas.Pipeline.AbrirPipelineHandler>();
            services.AddScoped<Esteira.Application.Entregas.Pipeline.IProjetoPorCaminhoQuery, Esteira.Data.Entregas.ProjetoPorCaminhoQuery>();
            services.AddScoped<Esteira.Application.Entregas.Pipeline.IDestinosDaPipelineQuery, Esteira.Data.Entregas.DestinosDaPipelineQuery>();
            services.AddScoped<Esteira.Application.Entregas.Pipeline.ITetoCustoDaAplicacaoQuery, Esteira.Data.Entregas.TetoCustoDaAplicacaoQuery>();
            // E1b: `Features:E1b`, lida da configuração a cada uso.
            services.AddScoped<Esteira.Application.Entregas.IOpcoesDaEntrega, OpcoesDaEntrega>();
            services.AddScoped<Esteira.Application.Entregas.IOpcoesDeAprovacao, OpcoesDeAprovacao>();
            services.AddScoped<Esteira.Application.Entregas.IOpcoesDaOrquestracao, OpcoesDaOrquestracao>();
            services.AddScoped<Esteira.Application.Entregas.Orquestracao.IOrquestradorDoFluxo, Esteira.Application.Entregas.Orquestracao.OrquestradorDoFluxo>();
            // E6.2: Cancelamento de Fluxo e de Entrega.
            services.AddScoped<Esteira.Application.Entregas.Cancelamento.ICancelamentoDeFatiaRepositorio, Esteira.Data.Entregas.CancelamentoDeFatiaRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Cancelamento.ICancelamentoDeFluxo, Esteira.Application.Entregas.Cancelamento.CancelamentoDeFluxo>();
            // E6.3: Rollback de produção e Voltar a Entrega.
            services.AddScoped<Esteira.Application.Entregas.Rollback.IRollbackRepositorio, Esteira.Data.Entregas.RollbackRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Rollback.IRollbackDeProducao, Esteira.Application.Entregas.Rollback.RollbackDeProducao>();
            // E5: Notas de entrega (`Features:E5`, lida pelo OpcoesDaOrquestracao).
            services.AddScoped<Esteira.Domain.Entregas.INotasRepositorio, Esteira.Data.Entregas.NotasRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.ILiberacaoRepositorio, Esteira.Data.Entregas.LiberacaoRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IFatiaExcluidaRepositorio, Esteira.Data.Entregas.FatiaExcluidaRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Liberacao.IControleDeFlags, Esteira.Application.Entregas.Liberacao.ControleDeFlags>();
            services.AddScoped<Esteira.Application.Entregas.Liberacao.IFatiaProntaParaExcluir, Esteira.Application.Entregas.Liberacao.FatiaProntaParaExcluir>();
            services.AddScoped<Esteira.Application.Entregas.Liberacao.ITravaDaLimpeza, Esteira.Data.Entregas.TravaDaLimpeza>();
            services.AddScoped<Esteira.Application.Entregas.Liberacao.IPedidoDeLimpeza,Esteira.Application.Entregas.Liberacao.PedidoDeLimpeza>();
            services.AddScoped<Esteira.Domain.Entregas.IInsumoDasNotasRepositorio, Esteira.Data.Entregas.InsumoDasNotasRepositorio>();
            services.AddScoped<Esteira.Domain.Entregas.IBackupPrePublicacaoRepositorio, Esteira.Data.Entregas.BackupPrePublicacaoRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Backups.IBackupsQuery, Esteira.Data.Entregas.BackupsQuery>();
            services.AddScoped<Esteira.Application.Entregas.Notas.INotasQuery, Esteira.Data.Entregas.NotasQuery>();
            services.AddScoped<Esteira.Application.Entregas.Notas.IGeradorDeNotas, Esteira.Application.Entregas.Notas.GeradorDeNotas>();
            services.AddScoped<Esteira.Application.Entregas.Orquestracao.IComentadorDoAtalho, Esteira.Application.Entregas.Orquestracao.ComentadorDoAtalho>();
            services.AddScoped<Esteira.Application.Entregas.Orquestracao.ReconciliadorDaProducao>();
            // E8b.4: lembrete semanal do bot na issue de limpeza (o serviço hospedado só age com Features:E8b).
            services.AddScoped<Esteira.Application.Entregas.Liberacao.ITravaDoLembrete, Esteira.Data.Entregas.TravaDoLembrete>();
            services.AddScoped<Esteira.Application.Entregas.Liberacao.LembreteDeLimpeza>();
            // E7.5: leitor de divergência dos flags de produção (o serviço hospedado só roda com Features:E7).
            services.AddScoped<Esteira.Application.Entregas.Liberacao.LeitorDeDivergenciaDeFlag>();
            // X3: `Pipeline:TetoCustoPadraoUsd` (X3.3 consolida o uso no esteira-abrir e no detalhe).
            services.AddScoped<Esteira.Application.Aplicacoes.IOpcoesDosAgentes, OpcoesDosAgentes>();
            // E2b: Excecoes vigentes (sem flag: sem Excecao gravada o conjunto e vazio). Reavaliacao da Etapa depois de ativar Excecao.
            services.AddScoped<Esteira.Application.Analises.IExcecoesVigentesQuery, Esteira.Data.Excecoes.ExcecoesVigentesQuery>();
            services.AddScoped<Esteira.Application.Excecoes.IReavaliacaoRepositorio, Esteira.Data.Excecoes.ReavaliacaoRepositorio>();
            services.AddScoped<Esteira.Application.Excecoes.IReavaliadorDeEtapas, Esteira.Application.Excecoes.ReavaliarEtapasHandler>();
            // E2b.3: pedir, decidir e consultar Excecoes (rotas sob Features:E2b).
            services.AddScoped<Esteira.Application.Excecoes.IExcecaoRepositorio, Esteira.Data.Excecoes.ExcecaoRepositorio>();
            services.AddScoped<Esteira.Application.Excecoes.IExcecaoQuery, Esteira.Data.Excecoes.ExcecaoQuery>();
            // E2b.4: Excecao em lote (leitura da Etapa e trava por Aplicacao+Ambiente).
            services.AddScoped<Esteira.Application.Excecoes.ILoteDeExcecoesRepositorio, Esteira.Data.Excecoes.LoteDeExcecoesRepositorio>();
            // E3.3: lote da E2b sem transacao propria, para o Atalho gravar tudo ou nada.
            services.AddScoped<Esteira.Application.Excecoes.ICriadorDeLote, Esteira.Application.Excecoes.CriadorDeLote>();
            // E2.2: `esteira-gate` (rota, avaliacao pela Politica, bloqueio da Etapa).
            services.AddScoped<Esteira.Application.Analises.IAnaliseRepositorio, Esteira.Data.Analises.AnaliseRepositorio>();
            services.AddScoped<Esteira.Application.Analises.Gate.IGateDaPipeline, Esteira.Application.Analises.Gate.AvaliarGateHandler>();
            // E2.3: `esteira-resultado` (so registra; bloqueia a Etapa em qa/hml).
            services.AddScoped<Esteira.Application.Analises.Resultado.IResultadoDaPipeline, Esteira.Application.Analises.Resultado.RegistrarResultadoHandler>();
            services.AddScoped<Esteira.Application.Entregas.Queries.Obter.IEntregaQuery, Esteira.Data.Entregas.EntregaQuery>();
            // E1c: lista paginada de Entregas (rota sob Features:E1c e E1b).
            services.AddScoped<Esteira.Application.Entregas.Queries.Listar.IListaDeEntregasQuery, Esteira.Data.Entregas.ListaDeEntregasQuery>();
            services.AddScoped<Esteira.Application.Entregas.Queries.Painel.IPainelDeEntregasQuery, Esteira.Data.Entregas.PainelDeEntregasQuery>();
            // E3b: caixa "Aguardando você" calculada na leitura. Uma fonte por tipo de item; a E3b.3 acrescenta as suas aqui.
            services.AddScoped<Esteira.Application.Aguardando.MontadorDaCaixa>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Data.Aguardando.FonteDeEtapasAguardando>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Data.Aguardando.FonteDeLiberacaoAguardando>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Data.Aguardando.FonteDeExcecaoPendente>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Application.Aguardando.FonteDeFatiaEmRevisao>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Application.Aguardando.FonteDeHotfixPronto>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Data.Aguardando.FonteParaCorrigir>();
            services.AddScoped<Esteira.Application.Aguardando.IFonteDeItens, Esteira.Data.Aguardando.FonteParaAcompanhar>();
            // E3b.4: aviso por e-mail das Decisões (o serviço hospedado só age com Features:E3b e as dela).
            services.AddScoped<Esteira.Application.Aguardando.Email.IOpcoesDoAviso, OpcoesDoAviso>();
            services.AddScoped<Esteira.Application.Aguardando.Email.IEnvioDeAvisoRepositorio, Esteira.Data.Aguardando.EnvioDeAvisoRepositorio>();
            services.AddScoped<Esteira.Application.Aguardando.Email.IPessoasParaAvisoQuery, Esteira.Data.Aguardando.PessoasParaAvisoQuery>();
            services.AddScoped<Esteira.Application.Aguardando.Email.EmissorDeAvisos>();
            services.AddScoped<Esteira.Application.Analises.Queries.IAnaliseLeituraQuery, Esteira.Data.Analises.AnaliseLeituraQuery>();
            services.AddScoped<Esteira.Application.Entregas.Queries.Obter.IUrlDoGitLab, UrlDoGitLab>();
            services.AddScoped<Esteira.Application.Entregas.Queries.Obter.IUrlDosAmbientes, UrlDosAmbientes>();
            services.AddScoped<Esteira.Application.Aplicacoes.IUrlDaDocumentacao, UrlDaDocumentacao>();
            services.AddScoped<IPapelRepositorio, PapelRepositorio>();
            services.AddScoped<IAcaoBotRepositorio, AcaoBotRepositorio>();
            services.AddScoped<IPendenciasQuery, PendenciasQuery>();
            services.AddScoped<Esteira.Domain.Eventos.IWebhookProjetoRepositorio, Esteira.Data.Eventos.WebhookProjetoRepositorio>();
            services.AddScoped<PreparadorDeDecisao>();
            services.AddScoped<IAcoesDaFatiaQuery, AcoesDaFatiaQuery>();
            services.AddScoped<IEntregasDasFatiasQuery, EntregasDasFatiasQuery>();
            services.AddScoped<Esteira.Application.Entregas.Queries.Abertura.IAberturaQuery, Esteira.Data.Entregas.AberturaQuery>();
            services.AddScoped<Esteira.Domain.Entregas.IContencaoEmProducaoRepositorio, Esteira.Data.Entregas.ContencaoEmProducaoRepositorio>();
            services.AddScoped<Esteira.Application.Entregas.Commands.Abrir.IAberturaDeEntrega, Esteira.Application.Entregas.Commands.Abrir.AberturaDeEntrega>();
            services.AddScoped<IOpcoesDeRevisao, OpcoesDeRevisao>();
            services.AddScoped<RevisaoDoPainel>();
            services.AddScoped<Esteira.Application.Fatias.ExpiracaoDoPreview>();
            services.AddScoped<ILiberacoesDoPainelQuery, Esteira.Data.Fatias.LiberacoesDoPainelQuery>();
            services.AddScoped<Esteira.Application.Fatias.SobreposicaoDaLiberacao>();
            services.AddScoped<RegistrarProgressoDaAcao>();
            services.AddScoped<ContextoGitLabDaAcao>();
            services.AddScoped<ConclusaoDaAcaoBot>();
            services.AddScoped<ExecutorDeAcaoBot>();
            services.AddScoped<ConsultaDePipelines>();
            services.AddScoped<Esteira.Application.Entregas.Execucoes.IProjetoNoGitLabQuery, Esteira.Data.Entregas.ProjetoNoGitLabQuery>();
            services.AddScoped<Esteira.Application.Eventos.IPipelinesPendentesQuery, Esteira.Data.Eventos.PipelinesPendentesQuery>();
            services.AddScoped<Esteira.Application.Eventos.ConferenciaDePipelines>();
            services.AddScoped<Esteira.Application.Entregas.Orquestracao.LiberadorDoQaDependente>();
            // T1.3: webhook do GitLab (Pipeline Hook e Merge Request Hook).
            services.AddScoped<Esteira.Application.Eventos.IProjetoDoWebhookQuery, Esteira.Data.Eventos.ProjetoDoWebhookQuery>();
            services.AddScoped<Esteira.Application.Eventos.ITratadorDeWebhookGitLab, Esteira.Application.Eventos.TratadorDeWebhookGitLab>();
            services.AddScoped<Esteira.Application.Eventos.IOpcoesDoWebhook, OpcoesDoWebhook>();
            services.AddScoped<Esteira.Application.Eventos.RegistradorDeWebhook>();
            services.AddScoped<Esteira.Application.Eventos.PartidaDoWebhook>();
            services.AddScoped<IPapelQuery, PapelQuery>();
            services.AddScoped<IPessoaQuery, PessoaQuery>();
            services.AddScoped<Esteira.Application.Auditoria.IEscopoDeAuditoria, Esteira.Application.Auditoria.EscopoDeAuditoria>();
            services.AddScoped<Esteira.Application.Interfaces.Auditoria.IAuditoriaQuery, AuditoriaQuery>();

            //Feature
            var application = typeof(ValidationBehavior<,>).Assembly;
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(application));
            services.AddValidatorsFromAssembly(application);
            services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
            services.AddTransient(typeof(IPipelineBehavior<,>), typeof(CacheBehavior<,>));
            services.AddTransient(typeof(IPipelineBehavior<,>), typeof(TransactionBehavior<,>));
        }
    }
}
