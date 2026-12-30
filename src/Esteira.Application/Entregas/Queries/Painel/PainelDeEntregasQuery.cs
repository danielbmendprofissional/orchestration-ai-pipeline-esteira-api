using System.Text.Json.Serialization;
using Esteira.Application.Aguardando;
using Esteira.Application.Aguardando.Email;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Queries.Painel
{
    // X2: painel de indicadores da lista de Entregas. Só leitura.
    public sealed record AbertasDto(int Total, int Aplicacoes);

    public sealed record EntregaBloqueadaDto(Guid Id, string? Nome, string Motivo);

    public sealed record BloqueadasOuComFalhaDto(int Total, IReadOnlyList<EntregaBloqueadaDto> Entregas);

    public sealed record AguardandoVoceDto(int Total, IReadOnlyList<AguardandoPorTipoDto> PorTipo);

    public sealed record AguardandoPorTipoDto(string Tipo, int Total);

    public sealed record TempoMedioAteProducaoDto(double? Horas, int Amostra);

    public sealed record IndicadoresDoPainelDto(
        AbertasDto Abertas,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AguardandoVoceDto? AguardandoVoce,
        BloqueadasOuComFalhaDto BloqueadasOuComFalha,
        TempoMedioAteProducaoDto TempoMedioAteProducao);

    public sealed record PublicacoesDaSemanaDto(string Semana, int Total);

    public sealed record GateDaSemanaDto(string Semana, int Liberado, int Bloqueado);

    public sealed record TempoPorEtapaDto(string Etapa, double? Horas, int Amostra);

    public sealed record AmbienteDoPainelDto(
        string Estado,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? EntregaId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntregaNome,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Versao);

    public sealed record ProjetoDoPainelDto(IdNomeDto Projeto, IdNomeDto Aplicacao, AmbienteDoPainelDto Qa,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AmbienteDoPainelDto? Hml, AmbienteDoPainelDto Prd);

    public sealed record PainelDeEntregasDto(
        IndicadoresDoPainelDto Indicadores,
        IReadOnlyList<PublicacoesDaSemanaDto> PublicacoesPorSemana,
        IReadOnlyList<GateDaSemanaDto> GatePorSemana,
        IReadOnlyList<TempoPorEtapaDto> TempoPorEtapa,
        IReadOnlyList<ProjetoDoPainelDto> Ambientes);

    // O que a consulta lê do banco, no escopo da pessoa.
    // `Publicacoes` e `Gate` têm um item por semana da janela (a mesma ordem de `Semanas`).
    public sealed record TempoMedioDoPainel(double? Horas, int Amostra);

    public sealed record GateDados(int Liberado, int Bloqueado);

    public sealed record DadosDoPainel(
        int AbertasTotal,
        int AbertasAplicacoes,
        IReadOnlyList<int> Publicacoes,
        IReadOnlyList<GateDados> Gate,
        TempoMedioDoPainel TempoAteProducao,
        IReadOnlyDictionary<EtapaDoPainel, TempoMedioDoPainel> TempoPorEtapa,
        int BloqueadasTotal,
        IReadOnlyList<EntregaBloqueadaDto> Bloqueadas,
        IReadOnlyList<ProjetoDoPainelDto> Ambientes);

    public interface IPainelDeEntregasQuery
    {
        // `aplicacaoIds` vazio = sem filtro; o filtro só restringe o que o papel já deixa ver. `semanas` são as segundas (UTC) da
        // janela, da mais antiga para a atual; a janela vai da primeira até o fim da última.
        Task<DadosDoPainel> LerAsync(
            IReadOnlyList<Guid> aplicacaoIds, IReadOnlyList<DateTime> semanas, string sub, bool ehMor, CancellationToken cancellationToken = default);
    }

    public sealed record PainelDeEntregasQuery(IReadOnlyList<Guid>? AplicacaoIds) : IRequest<Result<PainelDeEntregasDto>>;

    public static class JanelaDoPainel
    {
        public const int Semanas = 8;

        // A segunda-feira (UTC, 00:00) da semana de `agora`.
        public static DateTime SegundaDe(DateTime agora)
        {
            var utc = agora.ToUniversalTime().Date;
            return DateTime.SpecifyKind(utc.AddDays(-(((int)utc.DayOfWeek + 6) % 7)), DateTimeKind.Utc);
        }

        // As 8 segundas da janela, da mais antiga para a semana atual.
        public static IReadOnlyList<DateTime> Segundas(DateTime agora)
        {
            var atual = SegundaDe(agora);
            return Enumerable.Range(0, Semanas).Select(i => atual.AddDays(7 * (i - (Semanas - 1)))).ToList();
        }
    }

    // `aguardandoVoce` reaproveita o MontadorDaCaixa (a regra da caixa da E3b mora lá) e só existe com `Features:E3b` (IOpcoesDoAviso.Ligada).
    public sealed class PainelDeEntregasHandler(
        IPainelDeEntregasQuery query, IUsuarioAtual usuario, TimeProvider relogio, MontadorDaCaixa caixa, IOpcoesDoAviso e3b)
        : IRequestHandler<PainelDeEntregasQuery, Result<PainelDeEntregasDto>>
    {
        private static readonly (EtapaDoPainel Etapa, string Nome)[] Etapas =
            [(EtapaDoPainel.Abertura, "abertura"), (EtapaDoPainel.Qa, "qa"), (EtapaDoPainel.Hml, "hml"), (EtapaDoPainel.Prd, "prd"), (EtapaDoPainel.Liberacao, "liberacao")];

        public async Task<Result<PainelDeEntregasDto>> Handle(PainelDeEntregasQuery request, CancellationToken cancellationToken)
        {
            var segundas = JanelaDoPainel.Segundas(relogio.GetUtcNow().UtcDateTime);
            var dados = await query.LerAsync(request.AplicacaoIds ?? [], segundas, usuario.Id, usuario.EhMor, cancellationToken);
            var semanas = segundas.Select(s => s.ToString("yyyy-MM-dd")).ToList();
            var aguardando = e3b.Ligada ? await AguardandoVoceAsync(request.AplicacaoIds ?? [], cancellationToken) : null;

            return Result<PainelDeEntregasDto>.Sucesso(new PainelDeEntregasDto(
                new IndicadoresDoPainelDto(
                    new AbertasDto(dados.AbertasTotal, dados.AbertasAplicacoes),
                    aguardando,
                    new BloqueadasOuComFalhaDto(dados.BloqueadasTotal, dados.Bloqueadas),
                    new TempoMedioAteProducaoDto(dados.TempoAteProducao.Horas, dados.TempoAteProducao.Amostra)),
                semanas.Select((s, i) => new PublicacoesDaSemanaDto(s, dados.Publicacoes[i])).ToList(),
                semanas.Select((s, i) => new GateDaSemanaDto(s, dados.Gate[i].Liberado, dados.Gate[i].Bloqueado)).ToList(),
                Etapas.Select(e => new TempoPorEtapaDto(e.Nome, dados.TempoPorEtapa[e.Etapa].Horas, dados.TempoPorEtapa[e.Etapa].Amostra)).ToList(),
                dados.Ambientes));
        }

        // O cartão segue o filtro de Aplicação da tela, como os outros.
        private async Task<AguardandoVoceDto> AguardandoVoceAsync(IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken)
        {
            var itens = await caixa.MontarAsync(usuario.Id, usuario.EhMor, null, cancellationToken);
            var decisoes = itens.Where(i => i.Secao == "decisoes" && (aplicacoes.Count == 0 || aplicacoes.Contains(i.Aplicacao.Id))).ToList();
            var porTipo = decisoes.GroupBy(i => i.Tipo).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new AguardandoPorTipoDto(g.Key, g.Count())).ToList();
            return new AguardandoVoceDto(decisoes.Count, porTipo);
        }
    }
}
