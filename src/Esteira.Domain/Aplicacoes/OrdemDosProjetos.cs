namespace Esteira.Domain.Aplicacoes
{
    // ADR-0028: a API sempre roda antes do front. A ordem sai da Stack do Projeto (Angular depende de cada .NET da Aplicação),
    // sem ninguém marcar; o `Depende de` cadastrado continua valendo para as outras ordens. Projeto da própria Esteira fica fora.
    public static class OrdemDosProjetos
    {
        public static List<(long ProjetoId, long DependeDeProjetoId)> Arestas(
            IEnumerable<ProjetoEntity> projetos, IEnumerable<(long ProjetoId, long DependeDeProjetoId)> cadastradas)
        {
            var lista = projetos.Where(p => !p.DaPropriaEsteira).ToList();
            var apis = lista.Where(p => p.Stack == Stack.Dotnet).Select(p => p.Id).ToList();
            var fronts = lista.Where(p => p.Stack == Stack.Angular).Select(p => p.Id).ToList();
            var daStack = fronts.SelectMany(f => apis.Select(a => (ProjetoId: f, DependeDeProjetoId: a))).ToList();
            // Um cadastro que mande a API esperar o front contraria a regra e é ignorado.
            var contrarias = daStack.Select(a => (a.DependeDeProjetoId, a.ProjetoId)).ToHashSet();
            return daStack.Concat(cadastradas.Where(a => !contrarias.Contains(a))).Distinct().ToList();
        }
    }
}
