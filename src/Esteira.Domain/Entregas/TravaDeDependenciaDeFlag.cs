using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // Uma Fatia que vai ligar o flag de produção em um Projeto, nesta decisão.
    public sealed record AlvoDeFlag(string CodigoFatia, long ProjetoId);

    // E7 (spec 09, "Trava de dependência"): o flag de uma Fatia em um Projeto só liga se, em cada Projeto de que ele depende, a mesma
    // Fatia já está liberada (flag ligado e aplicado) ou vai na mesma decisão (a ordem das Ações resolve). Sem linha de flag no Projeto
    // de que depende, a Fatia não tem Fluxo ali e nada trava. A dependência entre Fatias diferentes fica para a E1a.
    public static class TravaDeDependenciaDeFlag
    {
        public const string Codigo = "flag.dependencia-nao-liberada";

        public static Result Validar(
            IReadOnlyCollection<AlvoDeFlag> naDecisao, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> dependencias,
            IReadOnlyCollection<FlagDoAmbienteEntity> flagsDeProducao, Func<long, string> nomeDoProjeto)
        {
            var arestas = dependencias.ToList();
            foreach (var alvo in naDecisao.OrderBy(a => a.CodigoFatia, StringComparer.Ordinal).ThenBy(a => a.ProjetoId))
            {
                foreach (var (_, dependeDe) in arestas.Where(a => a.ProjetoId == alvo.ProjetoId).OrderBy(a => a.DependeDeProjetoId))
                {
                    if (naDecisao.Any(a => a.ProjetoId == dependeDe && a.CodigoFatia == alvo.CodigoFatia))
                        continue;

                    var linha = flagsDeProducao.FirstOrDefault(f => f.ProjetoId == dependeDe && f.CodigoFatia == alvo.CodigoFatia);
                    if (linha is null || (linha.Ligado && linha.Estado == EstadoDoFlag.Aplicado))
                        continue;

                    return Result.Falha(new Erro(Codigo,
                        $"Libere antes a Fatia {alvo.CodigoFatia} no Projeto {nomeDoProjeto(dependeDe)}: o Projeto {nomeDoProjeto(alvo.ProjetoId)} depende dele.",
                        TipoErro.Conflict));
                }
            }

            return Result.Sucesso();
        }
    }
}
