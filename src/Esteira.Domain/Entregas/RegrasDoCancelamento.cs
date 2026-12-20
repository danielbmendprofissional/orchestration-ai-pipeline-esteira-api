namespace Esteira.Domain.Entregas
{
    // E6.2 (spec 11): regras puras do Cancelamento.
    public static class RegrasDoCancelamento
    {
        // Desvincular só vale se nenhum dos Projetos que ficam depende (direta ou transitivamente) do Projeto do Fluxo cancelado.
        // `dependencias`: (ProjetoId depende de DependeDeProjetoId), as do cadastro da Aplicação.
        public static bool AlgumDependeDoCancelado(
            long projetoCanceladoId, IEnumerable<long> projetosQueFicam, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> dependencias)
        {
            var arestas = dependencias.ToLookup(a => a.ProjetoId, a => a.DependeDeProjetoId);
            foreach (var inicio in projetosQueFicam)
            {
                var visitados = new HashSet<long>();
                var pilha = new Stack<long>([inicio]);
                while (pilha.Count > 0)
                {
                    foreach (var alvo in arestas[pilha.Pop()])
                    {
                        if (alvo == projetoCanceladoId)
                            return true;
                        if (visitados.Add(alvo))
                            pilha.Push(alvo);
                    }
                }
            }

            return false;
        }

        // Desvincular só vale se nenhum Fluxo que fica já foi publicado (prd concluída): a Liberação e o rollback dele apontariam para a Entrega
        // cancelada, e só o Fluxo mudaria de Entrega. (A LiberacaoDaFatia só nasce com a prd concluída, então esta checagem a cobre.)
        public static bool AlgumJaPublicado(IEnumerable<FluxoEntity> fluxosQueFicam)
            => fluxosQueFicam.Any(f => f.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido);
    }
}
