using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // E6 (spec 11-cancelamento-e-rollback.md, "Dados"): Cancelamento e reversão do Fluxo. Nada daqui é calculado do banco: são campos gravados uma vez.
    public sealed partial class FluxoEntity
    {
        public const int MotivoMinimo = 10;
        public const int MotivoMaximo = 2000;

        // Preenchidos juntos e uma vez (check no banco). O destino vale para todas as Fatias do Fluxo.
        public DateTime? CanceladoEm { get; private set; }
        public string? CanceladoPorSub { get; private set; }
        public string? CanceladoPorNome { get; private set; }
        public string? MotivoCancelamento { get; private set; }
        public DestinoDoCodigo? DestinoDoCodigo { get; private set; }
        public bool Cancelado => CanceladoEm is not null;

        // Preenchidos uma vez, no pedido do rollback.
        public DateTime? RevertidoEm { get; private set; }
        public long? RevertidoPorRollbackId { get; private set; }
        public bool Revertido => RevertidoEm is not null;

        // Rastro: a Entrega de onde este Fluxo saiu ao passar para uma Entrega própria (desvincular).
        public long? DesvinculadaDeEntregaId { get; private set; }

        // Vivo = conta para ocupação, fila, Superado, Substituir e estado da Entrega.
        public bool Vivo => !Superado && !Cancelado;

        // Operável = Vivo e não revertido: aceita decisão humana, entra na fila, ocupa Ambiente e pode ser Superado/Reexecutado. O Revertido continua "vivo"
        // para o estado da Entrega (a versão dele foi publicada), mas nada mais se decide sobre ele.
        public bool Operavel => Vivo && !Revertido;

        // Guarda de onde o Fluxo saiu ao desvincular; o EntregaId novo vem do relacionamento (a Entrega nova ainda não tem Id).
        public void RegistrarOrigemDoDesvinculo(long entregaOriginalId) => DesvinculadaDeEntregaId = entregaOriginalId;

        // Cancelável enquanto a prd não está concluida nem em execução e o Fluxo não está Superado, cancelado nem revertido. Não grava nada.
        public Result PodeCancelar()
        {
            if (!Vivo || Revertido)
                return Result.Falha(new Erro("cancelamento.fluxo-invalido", "O Fluxo já está Superado, cancelado ou revertido.", TipoErro.Conflict));

            var prd = Etapa(EtapaDoFluxo.Prd);
            if (prd.Estado == EstadoEtapa.Concluido)
                return Result.Falha(new Erro("cancelamento.fluxo-invalido", "A prd já foi concluída: o caminho é o Rollback.", TipoErro.Conflict));
            // Executando, ou confirmada e esperando o bot (a versão pode já estar reservada).
            if (prd.Estado == EstadoEtapa.Executando || (prd.Estado == EstadoEtapa.AguardandoAprovacao && prd.ConfirmadaEm is not null) || (Versao is not null && prd.Estado != EstadoEtapa.Falhou))
                return Result.Falha(new Erro("cancelamento.fluxo-invalido", "A prd está em execução: espere terminar ou falhar.", TipoErro.Conflict));

            return Result.Sucesso();
        }

        public Result Cancelar(DestinoDoCodigo destino, string motivo, string sub, string nome, DateTime em)
        {
            Guard.AgainstInvalidEnum<DestinoDoCodigo>(destino, nameof(destino));
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            var pode = PodeCancelar();
            if (!pode.IsSuccess)
                return pode;

            var texto = (motivo ?? string.Empty).Trim();
            if (texto.Length is < MotivoMinimo or > MotivoMaximo)
                return Result.Falha(new Erro("cancelamento.motivo-invalido", $"O motivo precisa ter de {MotivoMinimo} a {MotivoMaximo} caracteres.", TipoErro.Validation));

            CanceladoEm = em;
            CanceladoPorSub = sub;
            CanceladoPorNome = nome;
            MotivoCancelamento = texto;
            DestinoDoCodigo = destino;
            // Escreve cada Etapa (token de concorrência), como Superar: decisão lida antes do cancelamento perde a corrida.
            foreach (var etapa in _etapas)
                etapa.RegistrarSuperacao(em);
            return Result.Sucesso();
        }

        // Pedido do rollback: grava RevertidoEm e o rollback uma vez; o segundo pedido é recusado e mantém o primeiro.
        public Result RegistrarReversao(long rollbackId, DateTime em)
        {
            if (Revertido)
                return Result.Falha(new Erro("rollback.fluxo-invalido", "O Fluxo já foi revertido.", TipoErro.Conflict));

            RevertidoEm = em;
            RevertidoPorRollbackId = rollbackId;
            return Result.Sucesso();
        }

        // Desvincular: o Fluxo que fica passa para uma Entrega própria; guarda de onde saiu.
        public void PassarParaEntrega(long entregaId)
        {
            DesvinculadaDeEntregaId = EntregaId;
            EntregaId = entregaId;
        }
    }
}
