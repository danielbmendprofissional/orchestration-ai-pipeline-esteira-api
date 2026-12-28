using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Liberacao
{
    // E8.2: Excluir a Fatia Pronta para Entrega. Dentro da transação de quem chama. Não mexe em FlagDoAmbiente (a Fatia nunca foi publicada):
    // só grava a FatiaExcluida (motivo, nome, data, SemFlag) e audita. A issue de limpeza é da E8.3.
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> ExcluirProntaAsync(string codigoFatia, bool semFlag, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            if (auditoria is null || exclusoes is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências de ExcluirProntaAsync.");

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            if (await exclusoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken) is not null
                || await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken) is not null)
                return Result.Falha(ExclusaoErros.FatiaNaoPronta(codigo));

            // E8.5 (critério 10): Excluir × Abrir. Mesmo lock por Aplicação da abertura; relê "consta de Fluxo aberto" depois dele, pois a leitura
            // anterior (GitLab + Entregas) foi feita sem o lock e uma abertura pode ter commitado no meio.
            if (reserva is not null && (await reserva.TravarEListarEmEntregaAsync(contexto.AplicacaoId, [codigo], cancellationToken)).Count > 0)
                return Result.Falha(ExclusaoErros.FatiaEmEntrega(codigo));

            var exclusao = FatiaExcluidaEntity.Excluir(contexto.AplicacaoId, codigo, semFlag, contexto.Sub, contexto.Nome, motivo ?? string.Empty,
                relogio.GetUtcNow().UtcDateTime);
            if (!exclusao.IsSuccess)
                return Result.Falha([.. exclusao.Errors]);

            await exclusoes.AdicionarAsync(exclusao.Value, cancellationToken);
            auditoria.Registrar("FatiaExcluida", exclusao.Value.PublicId, AcaoAuditoria.Alterou, null,
                new { fatia = codigo, semFlag, motivo = exclusao.Value.MotivoExclusao },
                new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "excluiu a Fatia Pronta", ObjetoCodigo: codigo, Motivo: exclusao.Value.MotivoExclusao));
            return Result.Sucesso();
        }
    }
}
