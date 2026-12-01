using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // E4: fila FIFO por Projeto×Ambiente (hml e produção) de quem chegou com o Ambiente ocupado por outro Fluxo.
    // A invariante "um Fluxo entra uma vez por Ambiente" é o índice único FluxoId+Ambiente no banco.
    public sealed class FilaAmbienteEntity : EntityBase
    {
        private FilaAmbienteEntity() { }

        public long ProjetoId { get; private set; }
        public AmbienteDeploy Ambiente { get; private set; }
        public long FluxoId { get; private set; }
        public DateTime EntrouEm { get; private set; }

        // ocupacao: a ocupação lida do Projeto×Ambiente; fila: as entradas atuais do mesmo Projeto×Ambiente.
        // Sucesso com valor nulo: nada a enfileirar (Ambiente livre ou já é do próprio Fluxo). Já na fila: devolve a entrada existente.
        public static Result<FilaAmbienteEntity?> Entrar(
            OcupacaoAmbienteEntity? ocupacao, IReadOnlyCollection<FilaAmbienteEntity> fila,
            long projetoId, AmbienteDeploy ambiente, long fluxoId, DateTime quando)
        {
            if (ambiente is not (AmbienteDeploy.Hml or AmbienteDeploy.Producao))
                return Result<FilaAmbienteEntity?>.Falha(new Erro("fila.ambiente-invalido", "Só o hml e a produção têm fila.", TipoErro.Validation));

            var existente = fila.FirstOrDefault(f => f.FluxoId == fluxoId && f.Ambiente == ambiente);
            if (existente is not null)
                return Result<FilaAmbienteEntity?>.Sucesso(existente);

            if (ocupacao is null || ocupacao.FluxoId == fluxoId)
                return Result<FilaAmbienteEntity?>.Sucesso(null);

            return Result<FilaAmbienteEntity?>.Sucesso(new FilaAmbienteEntity
            {
                ProjetoId = projetoId,
                Ambiente = ambiente,
                FluxoId = fluxoId,
                EntrouEm = quando
            });
        }

        // FIFO: EntrouEm e, no empate, Id.
        public static FilaAmbienteEntity? Proximo(IEnumerable<FilaAmbienteEntity> fila)
            => fila.OrderBy(f => f.EntrouEm).ThenBy(f => f.Id).FirstOrDefault();

        // Posição do Fluxo na fila (1 = o próximo); nula se não está nela.
        public static int? Posicao(IEnumerable<FilaAmbienteEntity> fila, long fluxoId)
        {
            var ordem = fila.OrderBy(f => f.EntrouEm).ThenBy(f => f.Id).Select(f => f.FluxoId).ToList();
            var i = ordem.IndexOf(fluxoId);
            return i < 0 ? null : i + 1;
        }
    }
}
