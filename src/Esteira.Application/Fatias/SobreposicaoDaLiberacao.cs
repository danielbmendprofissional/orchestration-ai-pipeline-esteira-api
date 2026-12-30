using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Entregas.Queries.Obter;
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
        private readonly bool _e8b;
        private readonly IUrlDoGitLab? _gitlab;

        internal LiberacoesDoPainel(DateTime agora, Dictionary<Guid, DaAplicacao> porAplicacao, bool ligado, bool e8b = false, IUrlDoGitLab? gitlab = null)
        {
            _gitlab = gitlab;
            _agora = agora;
            _porAplicacao = porAplicacao;
            _ligado = ligado;
            _e8b = e8b;
        }

        private static int Dias(DateTime agora, DateTime desde) => Math.Max(0, (int)(agora - desde).TotalDays);

        // E8b: pendente = a linha `<código>-L` não existe ou não está `feito` no mapa (a mesma regra do `AvisosDeAbertura.Limpezas`).
        private static bool LimpezaPendente(IReadOnlyList<FatiaLida>? mapa, string codigo)
            => mapa is null || !mapa.Any(f => f.LimpezaDe is not null
                                              && f.LimpezaDe.Equals(codigo, StringComparison.OrdinalIgnoreCase) && AvisosDeAbertura.Feita(f));

        // Sem linha na tabela (ou desligado): o estado lido do GitLab, sem `liberacao` nem `permissoes`.
        // E8 (`Exclusoes` carregadas só com a flag ligada): a `FatiaExcluida` vira Excluída com `exclusao`; a Pronta sem linha, com flag
        // conhecido e fora de Entrega aberta (`entregaId` nulo), ganha `podeExcluir` para quem tem `ExcluirFatia`.
        public (EstadoDaFatia Estado, LiberacaoDoPainelDto? Liberacao, PermissoesDaLiberacaoDto? Permissoes, ExclusaoDaFatiaDto? Exclusao) Sobrepor(
            AplicacaoNoPainel app, FatiaLida fatia, Guid? entregaId = null, IReadOnlyList<FatiaLida>? mapa = null)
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
                    var idade = Dias(_agora, x.ExcluidaEm);
                    var pendente = LimpezaPendente(mapa, codigo);
                    return (EstadoDaFatia.Excluida, null, new PermissoesDaLiberacaoDto(false, false),
                        new ExclusaoDaFatiaDto(
                            PainelErros.Cortar(x.ExcluidaPorNome), PainelErros.Cortar(x.MotivoExclusao, 2000),
                            idade, x.SemFlag, issue,
                            issue is null && app.WorkspaceId is not null && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia),
                            _e8b ? pendente : null, _e8b ? pendente && idade > app.PrazoLimpezaDias : null, _e8b ? app.PrazoLimpezaDias : null));
                }

                var livre = fatia.Estado.Estado == EstadoDaFatia.ProntaParaEntrega && fatia.FlagConhecido && entregaId is null
                    && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia);
                return (fatia.Estado.Estado, null, livre ? new PermissoesDaLiberacaoDto(false, true) : null, null);
            }

            // E8b: a Liberação `excluida` sai como Excluída com o mesmo `exclusao` da E8 (idade desde a exclusão); `liberacao` segue como na E7b.
            if (_e8b && l.Estado == EstadoLiberacao.Excluida && dados.Exclusoes is not null)
            {
                var issue = l.IssueDeLimpezaNumero is { } n ? DestinoDaLimpeza.De(app, null)?.Issue(n) ?? new IssueDeLimpezaDto(n, null) : null;
                var idade = Dias(_agora, l.ExcluidaEm ?? l.CriadaEm);
                var pendente = LimpezaPendente(mapa, codigo);
                var excluida = new LiberacaoDoPainelDto(
                    EnumKebab.Texto(l.Estado), Dias(_agora, l.CriadaEm), l.LiberadaDepois,
                    l.DecididaPorNome is null ? null : PainelErros.Cortar(l.DecididaPorNome),
                    l.ExcluidaPorNome is null ? null : PainelErros.Cortar(l.ExcluidaPorNome),
                    l.MotivoExclusao is null ? null : PainelErros.Cortar(l.MotivoExclusao, 2000), l.EntregaId);
                return (EstadoDaFatia.Excluida, excluida, new PermissoesDaLiberacaoDto(false, false),
                    new ExclusaoDaFatiaDto(
                        PainelErros.Cortar(l.ExcluidaPorNome), PainelErros.Cortar(l.MotivoExclusao, 2000), idade, l.SemFlag, issue,
                        issue is null && app.WorkspaceId is not null && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia),
                        pendente, pendente && idade > app.PrazoLimpezaDias, app.PrazoLimpezaDias));
            }

            var estado = l.Estado switch
            {
                EstadoLiberacao.Aguardando or EstadoLiberacao.LiberadaEmParte => EstadoDaFatia.AguardandoLiberacao,
                EstadoLiberacao.Excluida => EstadoDaFatia.Excluida,
                _ => EstadoDaFatia.Liberada,
            };

            // Sem a decisão da Liberação da Entrega de origem (E7), a Fatia é candidata a ela: o estado fica, mas sem liberar/excluir aqui.
            var aguardando = l.Estado is EstadoLiberacao.Aguardando or EstadoLiberacao.LiberadaEmParte && !l.SemFlag && l.EntregaDecidida;
            var dto = new LiberacaoDoPainelDto(
                EnumKebab.Texto(l.Estado), Math.Max(0, (int)(_agora - l.CriadaEm).TotalDays), l.LiberadaDepois,
                l.DecididaPorNome is null ? null : PainelErros.Cortar(l.DecididaPorNome),
                l.ExcluidaPorNome is null ? null : PainelErros.Cortar(l.ExcluidaPorNome),
                l.MotivoExclusao is null ? null : PainelErros.Cortar(l.MotivoExclusao, 2000),
                l.EntregaId,
                PipelineUrl: _gitlab is null ? null : LinkDaPipeline.Montar(_gitlab, l.ProjetoCaminho, l.PipelineId));
            // E8b: Fatia aguardando passa a levar `vencida` (idade da publicação > prazo da Aplicação) e `prazoDias`.
            if (_e8b && l.Estado is EstadoLiberacao.Aguardando or EstadoLiberacao.LiberadaEmParte)
                dto = dto with { Vencida = dto.IdadeDias > app.PrazoLimpezaDias, PrazoDias = app.PrazoLimpezaDias };
            // Em `falha-ao-liberar`, `podeLiberar` habilita os gestos de falha (Reexecutar/Reaplicar/Desligar), gateados por LiberarFatia (como as rotas da E7); Excluir exige aguardando.
            var comFalha = l.Estado == EstadoLiberacao.FalhaAoLiberar && !l.SemFlag && l.EntregaDecidida;
            var permissoes = new PermissoesDaLiberacaoDto(
                (aguardando || comFalha) && dados.Acesso.Pode(OperacaoAplicacao.LiberarFatia),
                aguardando && l.Estado == EstadoLiberacao.Aguardando && dados.Acesso.Pode(OperacaoAplicacao.ExcluirFatia));
            return (estado, dto, permissoes, null);
        }
    }

    public sealed class SobreposicaoDaLiberacao(
        IOpcoesDaOrquestracao opcoes, ILiberacoesDoPainelQuery query, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, TimeProvider relogio, IOpcoesDaEntrega? opcoesDaEntrega = null,
        IUrlDoGitLab? gitlab = null)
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

            return new LiberacoesDoPainel(relogio.GetUtcNow().UtcDateTime, porAplicacao, true, e8b: opcoesDaEntrega?.E8bLigada == true && exclusoes is not null, gitlab: gitlab);
        }
    }
}
