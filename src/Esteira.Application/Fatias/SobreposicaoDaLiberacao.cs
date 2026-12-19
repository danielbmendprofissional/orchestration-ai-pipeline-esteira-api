using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas;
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

        internal sealed record DaAplicacao(AcessoAplicacao Acesso, Dictionary<string, LiberacaoNoPainel> PorCodigo);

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
        public (EstadoDaFatia Estado, LiberacaoDaFatiaDto? Liberacao, PermissoesDaLiberacaoDto? Permissoes) Sobrepor(AplicacaoNoPainel app, FatiaLida fatia)
        {
            if (!_ligado || !_porAplicacao.TryGetValue(app.Id, out var dados)
                || !dados.PorCodigo.TryGetValue(fatia.Codigo.ToUpperInvariant(), out var l))
                return (fatia.Estado.Estado, null, null);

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
            return (estado, dto, permissoes);
        }
    }

    public sealed class SobreposicaoDaLiberacao(
        IOpcoesDaOrquestracao opcoes, ILiberacoesDoPainelQuery query, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, TimeProvider relogio)
    {
        public bool Ligada => opcoes.E7bLigada;

        public async Task<LiberacoesDoPainel> CarregarAsync(IReadOnlyList<AplicacaoNoPainel> apps, CancellationToken cancellationToken = default)
        {
            if (!Ligada || apps.Count == 0)
                return LiberacoesDoPainel.Desligado;

            var linhas = await query.ListarAsync(apps.Select(a => a.Id).ToList(), cancellationToken);
            var porAplicacao = new Dictionary<Guid, LiberacoesDoPainel.DaAplicacao>();
            foreach (var app in apps)
            {
                var id = await acesso.ResolverIdAsync(app.Id, cancellationToken);
                if (id is null)
                    continue;

                var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
                var porCodigo = (linhas.TryGetValue(app.Id, out var lista) ? lista : [])
                    .GroupBy(l => l.CodigoFatia.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First());
                porAplicacao[app.Id] = new LiberacoesDoPainel.DaAplicacao(permissao, porCodigo);
            }

            return new LiberacoesDoPainel(relogio.GetUtcNow().UtcDateTime, porAplicacao, true);
        }
    }
}
