using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Excecoes
{
    public sealed record AchadoDoLote(string ChaveDoTipo, string Titulo, string Fonte, string? RegraId, SeveridadeAchado Severidade);

    // `ACriar`: tipos bloqueantes ainda não cobertos. `JaCobertas`: tipos bloqueantes já cobertos. `TotalDeTipos` = soma dos dois.
    public sealed record SelecaoDoLote(IReadOnlyList<AchadoDoLote> ACriar, int JaCobertas)
    {
        public int TotalDeTipos => ACriar.Count + JaCobertas;
    }

    // Seleção pura dos tipos de Achado que o lote aceita (spec 04-excecoes.md): os das severidades que EXCEDEM a Política do Ambiente,
    // medidas sobre os Achados da última pipeline, antes de descontar Exceções (um lote que perdeu a corrida vê tudo coberto, não erro).
    public static class LoteDeExcecoes
    {
        public const int MaxTipos = 200;

        public static SelecaoDoLote Selecionar(
            IReadOnlyCollection<AnaliseEntity> analises, PoliticaSeveridadeEntity politica, IReadOnlySet<string> cobertas)
        {
            var vazio = new SelecaoDoLote([], 0);
            if (politica.Modo == ModoPolitica.Avisa)
                return vazio;

            var achados = analises.SelectMany(a => a.Achados.Select(x => (Achado: x, a.Fonte))).ToList();
            int Contar(SeveridadeAchado s) => achados.Count(x => x.Achado.Severidade == s);
            var excedem = new HashSet<SeveridadeAchado>();
            if (politica.Critica is int c && Contar(SeveridadeAchado.Critica) > c) excedem.Add(SeveridadeAchado.Critica);
            if (politica.Alta is int al && Contar(SeveridadeAchado.Alta) > al) excedem.Add(SeveridadeAchado.Alta);
            if (politica.Media is int m && Contar(SeveridadeAchado.Media) > m) excedem.Add(SeveridadeAchado.Media);
            if (politica.Baixa is int b && Contar(SeveridadeAchado.Baixa) > b) excedem.Add(SeveridadeAchado.Baixa);
            if (excedem.Count == 0)
                return vazio;

            // Um por ChaveDoTipo: a mais grave primeiro; empate pela ordem de gravação.
            var tipos = achados.Where(x => excedem.Contains(x.Achado.Severidade))
                .GroupBy(x => x.Achado.ChaveDoTipo)
                .Select(g => g.OrderBy(x => x.Achado.Severidade).First())
                .OrderBy(x => x.Achado.Severidade)
                .Select(x => new AchadoDoLote(x.Achado.ChaveDoTipo, x.Achado.Titulo, x.Fonte, x.Achado.RegraId, x.Achado.Severidade))
                .ToList();
            return new SelecaoDoLote(tipos.Where(t => !cobertas.Contains(t.ChaveDoTipo)).ToList(), tipos.Count(t => cobertas.Contains(t.ChaveDoTipo)));
        }
    }
}
