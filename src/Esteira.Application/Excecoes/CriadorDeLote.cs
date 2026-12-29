using Esteira.Application.Analises;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;

namespace Esteira.Application.Excecoes
{
    // Um lote pedido por outro caso de uso (o Atalho, E3.3): os Achados saem da última pipeline (gate ou deploy) do `AmbienteDaEtapa`; Política, vigentes e Exceção
    // são do `AmbienteAlvo`. A validade, o nome e o motivo já chegam validados (ver `ExcecaoEntity.ValidarOrdemDeLote`).
    public sealed record NovoLoteDoAtalho(
        long AplicacaoId, long FluxoId, AmbienteDeploy AmbienteDaEtapa, AmbienteDeploy AmbienteAlvo, string OrdenadoPor, string Motivo, DateOnly ValidaAte, DateTime Em);

    // O lote SEM transação própria: quem chama abre a transação (`IUnitOfWork`), grava (SaveChanges) e decide commit ou rollback.
    // A trava por Aplicação+Ambiente só vale dentro dessa transação. Lote sem Achado bloqueante devolve 0 (no-op), não erro.
    public interface ICriadorDeLote
    {
        Task<Result<int>> CriarAsync(NovoLoteDoAtalho lote, CancellationToken cancellationToken = default);
    }

    public sealed class CriadorDeLote(
        ILoteDeExcecoesRepositorio lote, IReavaliacaoRepositorio reavaliacao, IAplicacaoRepositorio aplicacoes, IExcecoesVigentesQuery vigentes,
        IExcecaoRepositorio repositorio, IAuditoria auditoria, IUsuarioAtual usuario) : ICriadorDeLote
    {
        public async Task<Result<int>> CriarAsync(NovoLoteDoAtalho pedido, CancellationToken cancellationToken = default)
        {
            await lote.TravarAsync(pedido.AplicacaoId, pedido.AmbienteAlvo, cancellationToken);
            var cobertas = await vigentes.ObterChavesCobertasAsync(pedido.AplicacaoId, pedido.AmbienteAlvo, cancellationToken);
            var politica = await aplicacoes.ObterPoliticaAsync(pedido.AplicacaoId, ParaPolitica(pedido.AmbienteAlvo), cancellationToken);
            var analises = await reavaliacao.ListarAnalisesDoBloqueioAsync(pedido.FluxoId, pedido.AmbienteDaEtapa, cancellationToken);

            var selecao = politica is null
                ? new SelecaoDoLote([], 0)
                : LoteDeExcecoes.Selecionar(analises, politica, cobertas);
            if (selecao.TotalDeTipos == 0)
                return Result<int>.Sucesso(0);
            if (selecao.TotalDeTipos > LoteDeExcecoes.MaxTipos)
                return ExcecaoErros.LoteGrandeDemais;

            var pessoa = new PessoaDaExcecao(usuario.Id, usuario.Nome);
            var criadas = new List<ExcecaoEntity>();
            foreach (var tipo in selecao.ACriar)
            {
                var nova = ExcecaoEntity.DoLote(new NovoLoteDeExcecao(
                    pedido.AplicacaoId, tipo.ChaveDoTipo, tipo.Titulo, tipo.Fonte, tipo.RegraId, tipo.Severidade, [pedido.AmbienteAlvo],
                    pedido.ValidaAte, pedido.Motivo, pedido.OrdenadoPor, null, pedido.FluxoId), pessoa, pedido.Em);
                if (!nova.IsSuccess)
                    return ExcecaoErros.CorpoInvalido(nova.Errors[0].Message);
                criadas.Add(nova.Value);
            }

            foreach (var e in criadas)
            {
                await repositorio.AdicionarAsync(e, cancellationToken);
                auditoria.Registrar("Excecao", e.PublicId, AcaoAuditoria.Criou, null, PedirExcecaoHandler.Estado(e),
                    new DadosDoRegistro(e.AplicacaoId, CategoriaAuditoria.Excecao, Verbo: "aceitou em lote a Exceção",
                        ObjetoCodigo: e.ChaveDoTipo, Motivo: e.Motivo));
            }

            return Result<int>.Sucesso(criadas.Count);
        }

        private static AmbientePolitica ParaPolitica(AmbienteDeploy a) => a switch
        {
            AmbienteDeploy.Qa => AmbientePolitica.Qa,
            AmbienteDeploy.Hml => AmbientePolitica.Hml,
            _ => AmbientePolitica.Producao
        };
    }
}
