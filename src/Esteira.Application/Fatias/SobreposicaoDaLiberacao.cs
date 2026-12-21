using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Fatias
{
    // E7b: o que o Painel carregou da `LiberacaoDaFatia` do banco e dos papéis para as Aplicações da resposta.
    // O instantâneo do GitLab (Redis) nunca recebe isto: a sobreposição acontece só na resposta, por Aplicação.
    public sealed class LiberacoesDoPainel
    {
        public static readonly LiberacoesDoPainel Desligado = new(DateTime.MinValue, new Dictionary<Guid, DaAplicacao>(), false);

        internal sealed record DaAplicacao(
            AcessoAplicacao Acesso, Dictionary<string, LiberacaoNoPainel> PorCodigo, Dictionary<string, ExclusaoNoPainel>? Exclusoes = null);

        private readonly DateTime _agora;
        private readonly Dictionary<Guid, DaAplicacao> _porAplicacao;
        private readonly bool _ligado;

        internal LiberacoesDoPainel(DateTime agora, Dictionary<Guid, DaAplicacao> porAplicacao, bool ligado)
        {
            _agora = agora;
            _porAplicacao = porAplicacao;
            _ligado = ligado;
        }

        // Sem linha na tabela (ou desligado): o estado lido do GitLab, sem `liberacao` nem `permissoes`.
        // E8 (`Exclusoes` carregadas só com a flag ligada): a `FatiaExcluida` vira Excluída com `exclusao`; a Pronta sem linha, com flag
        // conhecido e fora de Entrega aberta (`entregaId` nulo), ganha `podeExcluir` para quem tem `ExcluirFatia`.
        public (EstadoDaFatia Estado, LiberacaoDaFatiaDto? Liberacao, PermissoesDaLiberacaoDto? Permissoes, ExclusaoDaFatiaDto? Exclusao) Sobrepor(
            AplicacaoNoPainel app, FatiaLida fatia, Guid? entregaId = null)
        {
            if (!_ligado || !_porAplicacao.TryGetValue(app.Id, out var dados))
                return (fatia.Estado.Estado, null, null, null);

            var codigo = fatia.Codigo.ToUpperInvariant();
            if (!dados.PorCodigo.TryGetValue(codigo, out var l))
            {
                if (dados.Exclusoes is null)
                    return (fatia.Estado.Estado, null, null, null);

                if (dados.Exclusoes.TryGetValue(codigo, out var x))
                {
                    var issue = x.IssueDeLimpezaNumero is { } n ? DestinoDaLimpeza.De(app, null)?.Issue(n) ?? new IssueDeLimpezaDto(n, null) : null;
                    return (EstadoDaFatia.Excluida, null, new PermissoesDaLiberacaoDto(false, false),
                        new ExclusaoDaFatiaDto(
                            PainelErros.Cortar(x.ExcluidaPorNome), PainelErros.Cortar(x.MotivoExclusao, 2000),
                            Math.Max(0, (int)(_agora - x.ExcluidaEm).TotalDays), x.SemFlag, issue,
                            issue is null && app.WorkspaceId is not null && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia)));
                }

                var livre = fatia.Estado.Estado == EstadoDaFatia.ProntaParaEntrega && fatia.FlagConhecido && entregaId is null
                    && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia);
                return (fatia.Estado.Estado, null, livre ? new PermissoesDaLiberacaoDto(false, true) : null, null);
            }

            var estado = l.Estado switch
            {
                EstadoLiberacao.Aguardando => EstadoDaFatia.AguardandoLiberacao,
                EstadoLiberacao.Excluida => EstadoDaFatia.Excluida,
                _ => EstadoDaFatia.Liberada,
            };

            // Sem a decisão da Liberação da Entrega de origem (E7), a Fatia é candidata a ela: o estado fica, mas sem liberar/excluir aqui.
            var aguardando = l.Estado == EstadoLiberacao.Aguardando && !l.SemFlag && l.EntregaDecidida;
            var dto = new LiberacaoDaFatiaDto(
                EnumKebab.Texto(l.Estado), Math.Max(0, (int)(_agora - l.CriadaEm).TotalDays), l.LiberadaDepois,
                l.DecididaPorNome is null ? null : PainelErros.Cortar(l.DecididaPorNome),
                l.ExcluidaPorNome is null ? null : PainelErros.Cortar(l.ExcluidaPorNome),
                l.MotivoExclusao is null ? null : PainelErros.Cortar(l.MotivoExclusao, 2000),
                l.EntregaId);
            // Em `falha-ao-liberar`, `podeLiberar` habilita os gestos de falha (Reexecutar/Reaplicar/Desligar), gateados por LiberarFatia (como as rotas da E7); Excluir exige aguardando.
            var comFalha = l.Estado == EstadoLiberacao.FalhaAoLiberar && !l.SemFlag && l.EntregaDecidida;
            var permissoes = new PermissoesDaLiberacaoDto(
                (aguardando || comFalha) && dados.Acesso.Pode(OperacaoAplicacao.LiberarFatia),
                aguardando && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia));
            return (estado, dto, permissoes, null);
        }
    }

    public sealed class SobreposicaoDaLiberacao(
        IOpcoesDaOrquestracao opcoes, ILiberacoesDoPainelQuery query, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, TimeProvider relogio, IOpcoesDaEntrega? opcoesDaEntrega = null)
    {
        public bool Ligada => opcoes.E7bLigada;

        public async Task<LiberacoesDoPainel> CarregarAsync(IReadOnlyList<AplicacaoNoPainel> apps, CancellationToken cancellationToken = default)
        {
            if (!Ligada || apps.Count == 0)
                return LiberacoesDoPainel.Desligado;

            var ids = apps.Select(a => a.Id).ToList();
            var linhas = await query.ListarAsync(ids, cancellationToken);
            var exclusoes = opcoesDaEntrega?.E8Ligada == true ? await query.ListarExclusoesAsync(ids, cancellationToken) : null;
            var porAplicacao = new Dictionary<Guid, LiberacoesDoPainel.DaAplicacao>();
            foreach (var app in apps)
            {
                var id = await acesso.ResolverIdAsync(app.Id, cancellationToken);
                if (id is null)
                    continue;

                var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
                var porCodigo = (linhas.TryGetValue(app.Id, out var lista) ? lista : [])
                    .GroupBy(l => l.CodigoFatia.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
                var porExclusao = exclusoes is null ? null
                    : (exclusoes.TryGetValue(app.Id, out var excluidas) ? excluidas : [])
                        .GroupBy(x => x.CodigoFatia.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
                porAplicacao[app.Id] = new LiberacoesDoPainel.DaAplicacao(permissao, porCodigo, porExclusao);
            }

            return new LiberacoesDoPainel(relogio.GetUtcNow().UtcDateTime, porAplicacao, true);
        }
    }
}
