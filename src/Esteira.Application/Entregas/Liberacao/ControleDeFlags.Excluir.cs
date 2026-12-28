using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7b.4: Excluir a Fatia aguardando com flag. Dentro da transação de quem chama. Não mexe em FlagDoAmbiente (já está desligado): só registra
    // a exclusão (estado, motivo, nome, data) e audita; a limpeza é da E8b.
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> ExcluirAsync(string codigoFatia, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            if (auditoria is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências de Excluir.");

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
            var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, cancellationToken);
            if (liberacao is null || entrega is null)
                return Result.Falha(new Erro("liberacao.fatia-nao-aguarda", $"A Fatia {codigo} não está aguardando liberação.", TipoErro.Conflict));

            // Sem a decisão da Liberação da E7 a Fatia ainda é candidata a ela: excluir aqui a deixaria pendente para sempre.
            if (entrega.LiberacaoDecididaEm is null)
                return Result.Falha(LiberacaoErros.EntregaSemDecisao);

            var pode = liberacao.PodeExcluir();
            if (!pode.IsSuccess)
                return pode;

            // Um comando de flag ainda aplicando na Fatia (Desligar recém-pedido): espera terminar.
            foreach (var projeto in entrega.Fluxos.Where(f => f.Vivo).Select(f => f.ProjetoId).Distinct())
                if (await liberacoes.ObterFlagAsync(projeto, codigo, cancellationToken) is { } linha)
                {
                    var livre = linha.PodeComandar();
                    if (!livre.IsSuccess)
                        return livre;
                }

            var excluida = liberacao.Excluir(contexto.Sub, contexto.Nome, motivo ?? string.Empty, relogio.GetUtcNow().UtcDateTime);
            if (!excluida.IsSuccess)
                return excluida;

            auditoria.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null,
                new { fatia = codigo, entregaDeOrigem = entrega.PublicId, motivo = liberacao.MotivoExclusao },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "excluiu a Fatia", ObjetoCodigo: codigo, Motivo: liberacao.MotivoExclusao));
            return Result.Sucesso();
        }
    }
}
