using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;

namespace Esteira.Application.Aguardando
{
    // Monta a caixa de uma pessoa na leitura (nada é gravado): Aplicações em que ela tem papel (MOR: todas), os candidatos de cada fonte,
    // a regra de papel e de autoria, e a ordem (seção, depois o mais antigo). Serve a rota e, na E3b.3, o job de e-mail (por isso recebe a pessoa).
    public sealed class MontadorDaCaixa(
        IPainelAplicacaoQuery aplicacoes, IAcessoAplicacaoQuery acessos, IEnumerable<IFonteDeItens> fontes, TimeProvider relogio)
    {
        public const string AvisoDeAutoaprovacao =
            "Foi você quem abriu ou pediu isto. Como MOR você pode decidir, mas é autoaprovação e pede o motivo.";

        public async Task<IReadOnlyList<ItemDaCaixaDto>> MontarAsync(string sub, bool ehMor, Guid? aplicacaoId, CancellationToken cancellationToken = default)
        {
            var visiveis = await aplicacoes.ListarVisiveisAsync(sub, ehMor, cancellationToken);
            if (aplicacaoId is { } pedida)
                visiveis = [.. visiveis.Where(a => a.Id == pedida)];

            // Banco em sequência: o DbContext não aceita consultas simultâneas.
            var comAcesso = new Dictionary<Guid, (Fatias.AplicacaoNoPainel App, AcessoAplicacao Acesso)>();
            foreach (var app in visiveis)
            {
                if (await acessos.ResolverIdAsync(app.Id, cancellationToken) is not { } id)
                    continue;

                var acesso = new AcessoAplicacao(ehMor, await acessos.PapeisAsync(id, sub, cancellationToken));
                if (acesso.EhMor || acesso.TemPapel)
                    comAcesso[app.Id] = (app, acesso);
            }

            if (comAcesso.Count == 0)
                return [];

            var contexto = new ContextoDaCaixa([.. comAcesso.Values.Select(x => x.App)], sub, ehMor);
            var agora = relogio.GetUtcNow().UtcDateTime;
            var itens = new List<(CandidatoDeItem Candidato, VereditoDoLeitor Veredito, (Fatias.AplicacaoNoPainel App, AcessoAplicacao Acesso) Dono)>();

            foreach (var fonte in fontes)
            {
                foreach (var candidato in await fonte.ListarAsync(contexto, cancellationToken))
                {
                    if (!comAcesso.TryGetValue(candidato.AplicacaoId, out var dono))
                        continue;

                    var veredito = (candidato.Regra ?? RegraPadrao(candidato))(dono.Acesso, sub);
                    if (veredito.Ve)
                        itens.Add((candidato, veredito, dono));
                }
            }

            return itens
                .OrderBy(i => (int)i.Candidato.Secao).ThenBy(i => i.Candidato.Desde).ThenBy(i => i.Candidato.Id, StringComparer.Ordinal)
                .Select(i => Item(i.Candidato, i.Veredito, i.Dono.App, agora))
                .ToList();
        }

        // Papel (ou MOR) para a operação; quem abriu/pediu não decide a própria Decisão, salvo o MOR (autoaprovação).
        private static Func<AcessoAplicacao, string, VereditoDoLeitor> RegraPadrao(CandidatoDeItem c) => (acesso, sub) =>
        {
            var ehAutor = c.AutorSub is not null && c.AutorSub == sub;
            var ve = acesso.Pode(c.Operacao) && (!ehAutor || acesso.EhMor);
            return new VereditoDoLeitor(ve, ve && ehAutor);
        };

        private static ItemDaCaixaDto Item(CandidatoDeItem c, VereditoDoLeitor v, Fatias.AplicacaoNoPainel app, DateTime agora)
            => new(
                c.Id, EnumKebab.Texto(c.Secao), c.Tipo, c.Titulo, c.Referencia, c.Contexto, c.Evidencias,
                new IdNomeDto(app.Id, app.Nome), EnumKebab.Texto(c.Papel), (int)Math.Max(0, (agora - c.Desde).TotalMinutes),
                $"/aguardando#item={c.Id}", v.Autoaprovacao ? AvisoDeAutoaprovacao : null, c.Acoes);
    }
}
