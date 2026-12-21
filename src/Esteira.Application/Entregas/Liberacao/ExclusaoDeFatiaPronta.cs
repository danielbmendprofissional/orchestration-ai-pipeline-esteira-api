using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Entregas.Liberacao
{
    // E8.2 (spec 13, "Erros"). `exclusao.motivo-invalido` vem do domínio (FatiaExcluidaEntity.Excluir).
    public static class ExclusaoErros
    {
        // Failure = 422 (ADR-0003): sem ler a spec não dá para saber se a Fatia tem flag, e a regra de bloqueio da Abertura depende disso.
        public static Erro FlagDesconhecido(string codigo) => new(
            "exclusao.flag-desconhecido", $"Não foi possível ler a spec da Fatia {codigo}, então não se sabe se ela tem flag; tente de novo quando a spec estiver legível.", TipoErro.Failure);

        public static Erro FatiaNaoPronta(string codigo) => new(
            "exclusao.fatia-nao-pronta", $"A Fatia {codigo} não está Pronta para Entrega.", TipoErro.Conflict);

        public static Erro FatiaEmEntrega(string codigo) => new(
            "exclusao.fatia-em-entrega", $"A Fatia {codigo} consta de uma Entrega aberta; cancele a Entrega antes de excluí-la.", TipoErro.Conflict);

        public static readonly Erro Conflito = new(
            "exclusao.conflito", "Outra decisão aconteceu agora sobre esta Fatia; recarregue e tente de novo.", TipoErro.Conflict);
    }

    // A Fatia Pronta que o Excluir leu do GitLab: `SemFlag` vem da spec (`flag: não`).
    public sealed record FatiaProntaLida(string Codigo, bool SemFlag, DestinoDaLimpeza? Destino = null);

    // E8.2: relê a Fatia no GitLab (sem o instantâneo de 60 s, como o PreparadorDeDecisao) e confere que está Pronta, fora de Entrega
    // aberta e com flag conhecido. GitLab fora = recusa (fail-closed, ADR-0008). Nada é gravado aqui.
    public interface IFatiaProntaParaExcluir
    {
        Task<Result<FatiaProntaLida>> LerAsync(Guid aplicacaoPublicId, string codigo, CancellationToken cancellationToken = default);
    }

    public sealed class FatiaProntaParaExcluir(
        IPainelAplicacaoQuery apps, IPainelDeFatias painel, IEntregasDasFatiasQuery entregas, IUsuarioAtual usuario) : IFatiaProntaParaExcluir
    {
        private static readonly Erro GitLabIndisponivel = new(
            "gitlab.indisponivel", "Não foi possível ler o GitLab agora. Tente novamente.", TipoErro.Failure);

        public async Task<Result<FatiaProntaLida>> LerAsync(Guid aplicacaoPublicId, string codigo, CancellationToken cancellationToken = default)
        {
            var visiveis = await apps.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken);
            var app = visiveis.FirstOrDefault(a => a.Id == aplicacaoPublicId);
            if (app is null)
                return Result<FatiaProntaLida>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var lido = await painel.ObterFrescoAsync(app.Entrada, cancellationToken);
            switch (lido.Situacao)
            {
                case SituacaoDoPainel.SemWorkspace:
                    return Result<FatiaProntaLida>.Falha(Fatias.Consultas.PainelErros.SemWorkspace);
                case SituacaoDoPainel.Falha:
                    return Result<FatiaProntaLida>.Falha(lido.Erro ?? GitLabIndisponivel);
            }

            var normalizado = (codigo ?? string.Empty).Trim().ToUpperInvariant();
            var fatia = lido.Fatias.FirstOrDefault(f => string.Equals(f.Codigo, normalizado, StringComparison.OrdinalIgnoreCase));
            if (fatia is null)
                return Result<FatiaProntaLida>.Falha(DecisaoErros.FatiaNaoEncontrada);
            if (fatia.Estado.Estado != EstadoDaFatia.ProntaParaEntrega)
                return Result<FatiaProntaLida>.Falha(ExclusaoErros.FatiaNaoPronta(fatia.Codigo));

            var emEntrega = await entregas.ListarAsync(app.Id, cancellationToken);
            if (emEntrega.ContainsKey(normalizado))
                return Result<FatiaProntaLida>.Falha(ExclusaoErros.FatiaEmEntrega(fatia.Codigo));
            if (!fatia.FlagConhecido)
                return Result<FatiaProntaLida>.Falha(ExclusaoErros.FlagDesconhecido(fatia.Codigo));

            return Result<FatiaProntaLida>.Sucesso(new FatiaProntaLida(fatia.Codigo.ToUpperInvariant(), !fatia.Flag, DestinoDaLimpeza.De(app, fatia)));
        }
    }
}
