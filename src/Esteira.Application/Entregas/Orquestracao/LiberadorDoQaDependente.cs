using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Orquestracao
{
    // ADR-0028: o qa do Fluxo que depende de outro (o front, da API) não dispara na abertura; dispara aqui, quando o deploy do
    // outro no qa termina. Roda no laço da consulta de pipelines, um lugar só para todos os caminhos (pipeline, Atalho, Exceção,
    // reexecução). Idempotente pela chave da Ação.
    public sealed class LiberadorDoQaDependente(
        IOpcoesDaOrquestracao opcoes, IConsultasDaOrquestracao consultas, IProjetoRepositorio projetos, IAcaoBotRepositorio acoes,
        IUnitOfWork uow, IPublishEndpoint publicador, TimeProvider relogio, ILogger<LiberadorDoQaDependente>? log = null)
    {
        public async Task ExecutarAsync(CancellationToken cancellationToken = default)
        {
            if (!opcoes.E4Ligada)
                return;

            foreach (var entrega in await consultas.ListarEntregasAbertasComQaNaoIniciadoAsync(cancellationToken))
            {
                var arestas = (await projetos.DependenciasDaAplicacaoAsync(entrega.AplicacaoId, cancellationToken))
                    .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
                var daEntrega = entrega.Fluxos.Select(f => f.ProjetoId).ToHashSet();

                foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && f.Sha is not null
                    && f.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.NaoIniciado
                    && arestas.Any(a => a.ProjetoId == f.ProjetoId && daEntrega.Contains(a.DependeDeProjetoId))
                    && OrdemDaEntrega.EsperaParaDisparar(f, entrega.Fluxos, arestas) is null))
                {
                    var tentativa = fluxo.Etapa(EtapaDoFluxo.Qa).TentativasDeDisparo;
                    var chave = AcaoBotEntity.MontarChaveDeFluxo(entrega.AplicacaoId, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, tentativa);
                    if (await acoes.ObterPorChaveAsync(chave, cancellationToken) is not null)
                        continue;

                    var acao = AcaoBotEntity.CriarDeFluxo(
                        entrega.AplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, tentativa,
                        entrega.AbertaPorPessoaId, relogio.GetUtcNow().UtcDateTime);
                    if (!acao.IsSuccess)
                    {
                        log?.LogWarning("Não foi possível disparar o qa do Fluxo {Fluxo} ({Codigo})", fluxo.PublicId, acao.Errors.FirstOrDefault()?.Code);
                        continue;
                    }

                    await acoes.AdicionarAsync(acao.Value, cancellationToken);
                    await publicador.Publish(
                        new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.DispararFluxo), string.Empty, acao.Value.ChaveIdempotencia),
                        cancellationToken);
                    await uow.SaveChangesAsync();
                }
            }
        }
    }
}
