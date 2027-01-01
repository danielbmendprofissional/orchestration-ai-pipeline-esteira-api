using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4.5 (critério 18, ADR-0021): ao usar o Atalho, uma Ação `comentar-atalho` por Fatia do Fluxo posta na MR da Fatia quem ordenou, o motivo
    // e quem usou o Atalho (o nome do humano no texto). Chamado DENTRO da transação do Atalho; as Ações saem pelo outbox na mesma transação.
    public interface IComentadorDoAtalho
    {
        Task<Result> PedirAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, string ordenadoPor, string motivo, string usadoPor, CancellationToken cancellationToken = default);
    }

    // Com Features:E4 desligada é inerte (comportamento da E3: o Atalho não escreve na MR).
    // A MR da Fatia não é gravada em lugar nenhum: a Ação nasce com MrIid 0 e o executor acha a MR pelo título `<Fatia> — ...`.
    // A chave de idempotência leva o Id do Fluxo no lugar da tentativa: um Atalho por Fluxo, e o mesmo código de Fatia em outro Fluxo não colide.
    public sealed class ComentadorDoAtalho(
        IOpcoesDaOrquestracao opcoes, IAcaoBotRepositorio acoes, IPublishEndpoint publicador, IAuditoria auditoria, TimeProvider relogio) : IComentadorDoAtalho
    {
        public async Task<Result> PedirAsync(
            ContextoDaOrquestracao contexto, FluxoEntity fluxo, string ordenadoPor, string motivo, string usadoPor, CancellationToken cancellationToken = default)
        {
            if (!opcoes.E4Ligada)
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            var texto = $"Atalho usado por {usadoPor}, por ordem de {ordenadoPor}.\nMotivo: {motivo}";

            foreach (var fatia in fluxo.Fatias)
            {
                var criada = AcaoBotEntity.Criar(
                    contexto.AplicacaoId, fatia.CodigoFatia, fluxo.ProjetoId, 0, TipoAcaoBot.ComentarAtalho, unchecked((int)fluxo.Id),
                    null, contexto.PessoaId, texto, agora);
                if (!criada.IsSuccess)
                    return Result.Falha([.. criada.Errors]);

                var acao = criada.Value;
                // Um segundo Atalho no mesmo Fluxo (primeiro o hml, depois o qa) não comenta de novo.
                if (await acoes.ObterPorChaveAsync(acao.ChaveIdempotencia, cancellationToken) is not null)
                    continue;
                await acoes.AdicionarAsync(acao, cancellationToken);
                await publicador.Publish(
                    new AcaoBotPedida(acao.PublicId, EnumKebab.Texto(acao.Tipo), acao.FatiaCodigo, acao.ChaveIdempotencia), cancellationToken);
                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null, new { fatia = acao.FatiaCodigo, acao = "comentar-atalho" },
                    new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, Verbo: "pediu o comentário do Atalho na MR", ObjetoCodigo: acao.FatiaCodigo));
            }

            return Result.Sucesso();
        }
    }
}
