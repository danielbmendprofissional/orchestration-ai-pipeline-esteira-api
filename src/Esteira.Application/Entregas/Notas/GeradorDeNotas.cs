using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Notas
{
    // E5.2 (spec 08): monta as Notas do Fluxo sem IA. Título = o da linha do mapa; texto = primeiro parágrafo da Ideia da spec (ou o título).
    // Roda fora da transação de quem o chama (lê o GitLab). Só cria as Notas que faltam e nunca toca nas existentes. Qualquer falha de leitura
    // deixa tudo como estava (as Notas ficam `pendente` e o botão Gerar tenta de novo); a segunda gravação simultânea perde no índice único e vira no-op.
    public sealed class GeradorDeNotas(
        IGitLab gitlab, IAplicacaoRepositorio aplicacoes, INotasRepositorio notas, IUnitOfWork uow, TimeProvider relogio,
        ILogger<GeradorDeNotas>? log = null) : IGeradorDeNotas
    {
        private const string BranchDoWorkspace = "main";
        private const string CaminhoDoMapa = "specs/README.md";

        public async Task<Result> GerarAsync(long aplicacaoId, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            // E3c: o hotfix não tem Fatias nem Notas.
            if (fluxo.TipoMudanca == TipoMudanca.Patch)
                return Result.Sucesso();

            try
            {
                var existentes = await notas.ListarDoFluxoAsync(fluxo.Id, cancellationToken);
                var faltam = fluxo.Fatias.Select(f => f.CodigoFatia)
                    .Where(c => !existentes.Any(n => string.Equals(n.CodigoFatia, c, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                var novas = new List<NotaDeEntregaEntity>();
                var agora = relogio.GetUtcNow().UtcDateTime;
                if (faltam.Count > 0)
                {
                    var lidas = await MontarAsync(aplicacaoId, fluxo.Id, faltam, agora, cancellationToken);
                    if (!lidas.IsSuccess)
                        return Result.Falha([.. lidas.Errors]);
                    novas.AddRange(lidas.Value);
                }

                foreach (var nota in novas)
                    await notas.AdicionarAsync(nota, cancellationToken);
                fluxo.MarcarNotasGeradas(agora);

                try
                {
                    await uow.SaveChangesAsync();
                }
                catch (ViolacaoDeUnicidadeException)
                {
                    // Outra geração (esteira-abrir × Gerar, ou duas Gerar) gravou antes: vale a dela, esta vira no-op.
                    uow.Descartar([.. novas]);
                }
                catch (ConcorrenciaOtimistaException)
                {
                    // Outro fato gravou o Fluxo entre a leitura e esta gravação (o marcador vai junto): nada foi gravado, o Fluxo segue pendente.
                    uow.Descartar([.. novas]);
                    return Result.Falha(NotasErros.ConflitoDeGeracao);
                }

                return Result.Sucesso();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning("Notas do Fluxo {Fluxo}: geração falhou ({Tipo}); ficam pendentes.", fluxo.PublicId, ex.GetType().Name);
                return Result.Falha(NotasErros.LeituraIndisponivel);
            }
        }

        // E5.3: mesma montagem da geração, sem gravar. Falha de leitura (inclusive exceção do adaptador) vira `notas.leitura-indisponivel`.
        public async Task<Result<NotaMontada>> MontarAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default)
        {
            try
            {
                var montadas = await MontarAsync(aplicacaoId, 0, [codigoFatia.Trim().ToUpperInvariant()], relogio.GetUtcNow().UtcDateTime, cancellationToken);
                if (!montadas.IsSuccess)
                    return Result<NotaMontada>.Falha([.. montadas.Errors]);
                var nota = montadas.Value[0];
                return Result<NotaMontada>.Sucesso(new NotaMontada(nota.Titulo, nota.Texto));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning("Notas: remontagem da Fatia falhou ({Tipo}).", ex.GetType().Name);
                return Result<NotaMontada>.Falha(NotasErros.LeituraIndisponivel);
            }
        }

        private async Task<Result<List<NotaDeEntregaEntity>>> MontarAsync(
            long aplicacaoId, long fluxoId, List<string> faltam, DateTime agora, CancellationToken ct)
        {
            var aplicacao = await aplicacoes.ObterAsync(aplicacaoId, ct);
            if (aplicacao?.WorkspaceGitLabId is not { } workspace)
                return Result<List<NotaDeEntregaEntity>>.Falha(NotasErros.LeituraIndisponivel);

            var grupo = aplicacao.GrupoGitLabCaminho;
            var mapa = await gitlab.ObterArquivoAsync(grupo, workspace, CaminhoDoMapa, BranchDoWorkspace, ct);
            if (!mapa.IsSuccess)
                return Result<List<NotaDeEntregaEntity>>.Falha(NotasErros.LeituraIndisponivel);

            var linhas = LeitorDoMapa.Ler(mapa.Value);
            var criadas = new List<NotaDeEntregaEntity>();
            foreach (var codigo in faltam)
            {
                var linha = linhas.FirstOrDefault(l => string.Equals(l.Codigo, codigo, StringComparison.OrdinalIgnoreCase));
                var titulo = string.IsNullOrWhiteSpace(linha?.Titulo) ? codigo : Cortar(linha!.Titulo, NotaDeEntregaEntity.LimiteDoTitulo);

                string? ideia = null;
                if (!string.IsNullOrWhiteSpace(linha?.CaminhoSpec))
                {
                    var spec = await gitlab.ObterArquivoAsync(grupo, workspace, linha.CaminhoSpec, BranchDoWorkspace, ct);
                    if (!spec.IsSuccess)
                        return Result<List<NotaDeEntregaEntity>>.Falha(NotasErros.LeituraIndisponivel);
                    ideia = LeitorDaIdeia.PrimeiroParagrafo(spec.Value);
                }

                var nota = NotaDeEntregaEntity.Criar(fluxoId, codigo, titulo, ideia ?? titulo, agora);
                if (!nota.IsSuccess)
                    return Result<List<NotaDeEntregaEntity>>.Falha([.. nota.Errors]);
                criadas.Add(nota.Value);
            }

            return Result<List<NotaDeEntregaEntity>>.Sucesso(criadas);
        }

        private static string Cortar(string texto, int limite) => texto.Length > limite ? texto[..limite] : texto;
    }
}
