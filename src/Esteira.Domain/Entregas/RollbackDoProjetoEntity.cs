using System.Text.RegularExpressions;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (pedido, executando, concluido, falhou).
    public enum EstadoDoRollback { Pedido, Executando, Concluido, Falhou }

    // E6 (spec 11, "Dados"): o Rollback de produção de um Projeto para o Artefato anterior. No máximo um travando por Projeto
    // (índice único filtrado no banco): o Projeto está "em rollback" enquanto ele roda ou `falhou`.
    // O token de concorrência (xmin) está na configuration.
    public sealed partial class RollbackDoProjetoEntity : EntityBase
    {
        private RollbackDoProjetoEntity() { }

        public long ProjetoId { get; private set; }
        public long EntregaId { get; private set; }
        public long FluxoRevertidoId { get; private set; }
        public long FluxoAlvoId { get; private set; }
        public string ShaAlvo { get; private set; } = default!;
        public string Motivo { get; private set; } = default!;
        public string PedidoPorSub { get; private set; } = default!;
        public string PedidoPorNome { get; private set; } = default!;
        public DateTime PedidoEm { get; private set; }
        public EstadoDoRollback Estado { get; private set; }
        // MOR segue com `contract` aplicado, com motivo próprio (auditado).
        public bool ContractIgnorado { get; private set; }
        public string? MotivoContract { get; private set; }
        public DateTime? ConcluidoEm { get; private set; }
        // A correção publicada (o Fluxo que concluiu a prd depois do rollback) encerra a trava.
        public DateTime? EncerradoEm { get; private set; }
        public long? EncerradoPorFluxoId { get; private set; }
        // Reexecutar sobe a tentativa (compõe a chave da Ação).
        public int Tentativa { get; private set; }
        // Voltar a Entrega: o rollback do Projeto seguinte, só pedido ao consumer quando este conclui.
        public long? ProximoDaCadeiaId { get; private set; }

        public bool Aberto => EncerradoEm is null;
        // A trava do Projeto vale só enquanto o rollback roda ou falhou. Concluído e ainda `Aberto` (nada publicado depois), a próxima
        // Abertura só avisa e pede a confirmação.
        public bool Trava => Aberto && Estado != EstadoDoRollback.Concluido;

        public static Result<RollbackDoProjetoEntity> Pedir(
            long projetoId, long entregaId, long fluxoRevertidoId, long fluxoAlvoId, string shaAlvo,
            string motivo, string sub, string nome, DateTime em, bool ignorarContract = false, string? motivoContract = null)
        {
            if (shaAlvo is null || !ShaValido().IsMatch(shaAlvo))
                return new Erro("rollback.sha-invalido", "O SHA alvo precisa ter 40 caracteres hexadecimais minúsculos.", TipoErro.Validation);

            var texto = (motivo ?? string.Empty).Trim();
            if (texto.Length is < FluxoEntity.MotivoMinimo or > FluxoEntity.MotivoMaximo)
                return new Erro("rollback.motivo-invalido", $"O motivo precisa ter de {FluxoEntity.MotivoMinimo} a {FluxoEntity.MotivoMaximo} caracteres.", TipoErro.Validation);

            string? textoContract = null;
            if (ignorarContract)
            {
                textoContract = (motivoContract ?? string.Empty).Trim();
                if (textoContract.Length is < FluxoEntity.MotivoMinimo or > FluxoEntity.MotivoMaximo)
                    return new Erro("rollback.motivo-contract-invalido",
                        $"Ignorar o contract exige um motivo próprio de {FluxoEntity.MotivoMinimo} a {FluxoEntity.MotivoMaximo} caracteres.", TipoErro.Validation);
            }

            return Result<RollbackDoProjetoEntity>.Sucesso(new RollbackDoProjetoEntity
            {
                ProjetoId = projetoId,
                EntregaId = entregaId,
                FluxoRevertidoId = fluxoRevertidoId,
                FluxoAlvoId = fluxoAlvoId,
                ShaAlvo = shaAlvo,
                Motivo = texto,
                PedidoPorSub = sub,
                PedidoPorNome = nome,
                PedidoEm = em,
                Estado = EstadoDoRollback.Pedido,
                ContractIgnorado = ignorarContract,
                MotivoContract = textoContract,
                Tentativa = 1
            });
        }

        // pedido -> executando (o consumer pegou a Ação).
        public Result Iniciar(DateTime em) => Transitar(EstadoDoRollback.Pedido, EstadoDoRollback.Executando, em);

        // executando -> concluido; repetir é idempotente (reentrega do webhook) e mantém a primeira data.
        public Result Concluir(DateTime em)
        {
            if (Estado == EstadoDoRollback.Concluido)
                return Result.Sucesso();

            // Um `success` tardio vale mesmo com o rollback já `falhou` (cadeia parada, pipeline já disparada): a produção foi revertida.
            var r = Transitar(Estado == EstadoDoRollback.Falhou ? EstadoDoRollback.Falhou : EstadoDoRollback.Executando, EstadoDoRollback.Concluido, em);
            if (r.IsSuccess)
                ConcluidoEm = em;
            return r;
        }

        // executando -> falhou; o Projeto continua em rollback. Repetir é idempotente.
        public Result Falhar(DateTime em)
            => Estado == EstadoDoRollback.Falhou ? Result.Sucesso() : Transitar(EstadoDoRollback.Executando, EstadoDoRollback.Falhou, em);

        // E6.4: o seguinte da cadeia que nunca rodou porque o anterior falhou: pedido -> falhou. Repetir é idempotente.
        public Result CancelarNaCadeia()
            => Estado == EstadoDoRollback.Falhou ? Result.Sucesso() : Transitar(EstadoDoRollback.Pedido, EstadoDoRollback.Falhou, default);

        // E6.2 (desvincular): o rollback ainda aberto do Fluxo desvinculado segue a Entrega nova.
        public void PassarParaEntrega(long entregaId) => EntregaId = entregaId;

        // falhou -> pedido, tentativa + 1 (a Ação nova leva chave nova).
        public Result Reexecutar()
        {
            if (Estado != EstadoDoRollback.Falhou)
                return TransicaoInvalida(EstadoDoRollback.Pedido);

            Estado = EstadoDoRollback.Pedido;
            Tentativa++;
            return Result.Sucesso();
        }

        // A correção concluiu a produção depois do rollback: só um rollback concluido se encerra, uma vez (mantém a primeira).
        public Result Encerrar(long porFluxoId, DateTime em)
        {
            if (!Aberto)
                return Result.Sucesso();
            if (Estado != EstadoDoRollback.Concluido)
                return Result.Falha(new Erro("rollback.transicao-invalida", "Só um rollback concluído se encerra.", TipoErro.Conflict));

            EncerradoEm = em;
            EncerradoPorFluxoId = porFluxoId;
            return Result.Sucesso();
        }

        public void LigarProximoDaCadeia(long rollbackId) => ProximoDaCadeiaId = rollbackId;

        private Result Transitar(EstadoDoRollback de, EstadoDoRollback para, DateTime em)
        {
            if (Estado != de)
                return TransicaoInvalida(para);

            Estado = para;
            return Result.Sucesso();
        }

        private Result TransicaoInvalida(EstadoDoRollback para)
            => Result.Falha(new Erro("rollback.transicao-invalida", $"O rollback não pode ir de {Estado} para {para}.", TipoErro.Conflict));

        [GeneratedRegex("^[0-9a-f]{40}$")]
        private static partial Regex ShaValido();
    }

    // E6 (spec 11, "Dados"): o destino do código de cada Fatia de um Fluxo cancelado. Só `reverter` fica aberto (a seleção de Entrega
    // nova exclui a Fatia até a E8/E8b fecharem); `absorver` é só rastro. Único por Fluxo+CodigoFatia.
    public sealed class CancelamentoDeFatiaEntity : EntityBase
    {
        private CancelamentoDeFatiaEntity() { }

        public long AplicacaoId { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public long FluxoId { get; private set; }
        public DestinoDoCodigo Destino { get; private set; }
        public string Motivo { get; private set; } = default!;
        public string CanceladoPorSub { get; private set; } = default!;
        public string CanceladoPorNome { get; private set; } = default!;
        public DateTime CanceladoEm { get; private set; }

        public bool Aberto => Destino == DestinoDoCodigo.Reverter;

        public static Result<CancelamentoDeFatiaEntity> Criar(
            long aplicacaoId, string codigoFatia, long fluxoId, DestinoDoCodigo destino, string motivo, string sub, string nome, DateTime em)
        {
            var texto = (motivo ?? string.Empty).Trim();
            if (texto.Length is < FluxoEntity.MotivoMinimo or > FluxoEntity.MotivoMaximo)
                return new Erro("cancelamento.motivo-invalido", $"O motivo precisa ter de {FluxoEntity.MotivoMinimo} a {FluxoEntity.MotivoMaximo} caracteres.", TipoErro.Validation);

            return Result<CancelamentoDeFatiaEntity>.Sucesso(new CancelamentoDeFatiaEntity
            {
                AplicacaoId = aplicacaoId,
                CodigoFatia = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant(),
                FluxoId = fluxoId,
                Destino = destino,
                Motivo = texto,
                CanceladoPorSub = sub,
                CanceladoPorNome = nome,
                CanceladoEm = em
            });
        }
    }
}
