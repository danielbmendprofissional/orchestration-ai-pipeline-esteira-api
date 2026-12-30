using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Notas
{
    public static class NotasErros
    {
        public static readonly Erro FluxoNaoComecou = new("notas.fluxo-nao-comecou", "O QA deste Fluxo ainda não começou.", TipoErro.Conflict);
        public static readonly Erro FluxoSuperado = new("notas.fluxo-superado", "O Fluxo foi Superado; as Notas não aceitam escrita.", TipoErro.Conflict);
        public static readonly Erro NaoEncontrada = new("notas.nao-encontrada", "Nota não encontrada.", TipoErro.NotFound);
        public static readonly Erro ConflitoDeEdicao = new(
            "notas.conflito-de-edicao", "A Nota mudou desde que você a abriu; recarregue e tente de novo.", TipoErro.Conflict);
        public static readonly Erro ConflitoDeGeracao = new("notas.conflito-de-geracao", "Outra gravação no Fluxo aconteceu agora; tente gerar de novo.", TipoErro.Conflict);
        public static readonly Erro LeituraIndisponivel = new(
            "notas.leitura-indisponivel", "Não foi possível ler o mapa e as specs agora. Tente novamente.", TipoErro.Unavailable);
    }

    // Regras de estado compartilhadas pela leitura, pela geração e (E5.3) pela edição.
    public static class RegrasDasNotas
    {
        // As Notas nascem quando o Fluxo começa: o qa; com o Atalho, que pula o qa, a produção confirmada. Vale com e sem HML.
        public static bool Comecou(FluxoEntity fluxo)
        {
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            return new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml }.Any(e => fluxo.Etapa(e).Estado is not (EstadoEtapa.NaoIniciado or EstadoEtapa.Pulada))
                || prd.ConfirmadaEm is not null || prd.Estado is not (EstadoEtapa.NaoIniciado or EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Pulada);
        }

        // Fluxo Superado: notas.fluxo-superado; cancelado: fluxo.cancelado (mesmo erro das decisões).
        public static Erro RecusaDeEscrita(FluxoEntity fluxo) => fluxo.Superado ? NotasErros.FluxoSuperado : Orquestracao.OrquestracaoErros.FluxoCancelado;

        public static string Estado(FluxoEntity fluxo)
            => fluxo.TipoMudanca == TipoMudanca.Patch || !Comecou(fluxo) ? "indisponivel" : fluxo.NotasGeradasEm is null ? "pendente" : "pronta";
    }

    public sealed record NotaDto(string CodigoFatia, string Titulo, string Texto, string Origem, string? EditadaPor, DateTime? EditadaEm, int Versao);

    public sealed record EndpointMudadoDto(string Metodo, string Caminho, string Mudanca, string? Resumo);

    public sealed record RotaMudadaDto(string Caminho, string Mudanca);

    public sealed record ScreenshotDto(string Rota, string Url);

    public sealed record MudancasTecnicasDto(
        IReadOnlyList<EndpointMudadoDto> Endpoints, IReadOnlyList<RotaMudadaDto> Rotas, IReadOnlyList<ScreenshotDto> Screenshots, DateTime RecebidoEm);

    public sealed record PermissoesDasNotasDto(bool PodeEditar, bool PodeGerar);

    public sealed record NotasDoFluxoDto(
        string Estado, IReadOnlyList<NotaDto> Notas, MudancasTecnicasDto? MudancasTecnicas, PermissoesDasNotasDto Permissoes);

    public sealed record ObterNotasQuery(Guid EntregaId, Guid FluxoId) : IRequest<Result<NotasDoFluxoDto>>;

    public sealed record GerarNotasCommand(Guid EntregaId, Guid FluxoId) : IRequest<Result>;

    // E5.3: `Texto`/`Versao` anuláveis de propósito: ausência cai em notas.texto-invalido (422) / conflito (409), não em erro de binding.
    public sealed record EditarNotaCommand(Guid EntregaId, Guid FluxoId, string CodigoFatia, string? Texto, int? Versao) : IRequest<Result>;

    public sealed record RegenerarNotaCommand(Guid EntregaId, Guid FluxoId, string CodigoFatia) : IRequest<Result>;

    // Título e texto como a Esteira os monta (mapa + spec), sem gravar.
    public sealed record NotaMontada(string Titulo, string Texto);

    // Leitura (EsteiraReadContext): Notas do Fluxo na ordem de criação e o insumo do CI, se existir.
    public sealed record NotasLidas(IReadOnlyList<NotaDeEntregaEntity> Notas, InsumoDasNotasEntity? Insumo);

    public interface INotasQuery
    {
        Task<NotasLidas> ObterAsync(long fluxoId, CancellationToken cancellationToken = default);
    }

    // Monta e grava as Notas que faltam. Não lança para o chamador: GitLab fora do ar devolve `notas.leitura-indisponivel` e nada é gravado.
    public interface IGeradorDeNotas
    {
        Task<Result> GerarAsync(long aplicacaoId, FluxoEntity fluxo, CancellationToken cancellationToken = default);

        // E5.3: o texto montado de uma Fatia (para Regenerar). GitLab fora/sem workspace -> `notas.leitura-indisponivel`.
        Task<Result<NotaMontada>> MontarAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default);
    }
}
