using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7.5 (spec 09, "Leitor de divergência"; critérios 18 e 19): lê os flags de produção gravados no repositório de deploy (o `features.env` do
    // overlay de cada Destino) pela API do GitLab e compara com o banco. O cluster segue o Git pelo Argo (selfHeal). Nunca corrige: só
    // abre/resolve DivergenciaDeFlag (o humano usa Reaplicar) e não escreve nada no GitLab nem no cluster.
    public sealed class LeitorDeDivergenciaDeFlag(
        IOpcoesDaOrquestracao opcoes, ILiberacaoRepositorio liberacoes, IAplicacaoRepositorio aplicacoes, IProjetoRepositorio projetos,
        IDestinosDaPipelineQuery destinos, IGitLab gitlab, IUnitOfWork uow, IAuditoria auditoria, TimeProvider relogio,
        ILogger<LeitorDeDivergenciaDeFlag> log)
    {
        public const string CodigoIncompleta = "flag.leitura-incompleta";
        private const string ArquivoDeFlags = "features.env";
        private const string ArquivoDoOverlay = "kustomization.yaml";
        private const string AmbienteNoOverlay = "production";

        // Uma passada: cada Projeto com linha de flag e Fluxo vigente em produção.
        public async Task ExecutarAsync(CancellationToken ct = default)
        {
            if (!opcoes.E7Ligada)
                return;

            foreach (var projetoId in await liberacoes.ListarProjetosComFlagAsync(ct))
            {
                try
                {
                    await LerProjetoAsync(projetoId, ct);
                }
                catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                {
                    log.LogInformation("Leitura de flags do Projeto {Projeto}: outra gravação concluiu antes; o vencedor prevalece.", projetoId);
                    uow.DescartarRastreamento();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Leitura de flags do Projeto {Projeto} falhou ({Tipo}); segue na próxima passada.", projetoId, ex.GetType().Name);
                    uow.DescartarRastreamento();
                }
            }
        }

        private async Task LerProjetoAsync(long projetoId, CancellationToken ct)
        {
            if (await liberacoes.ObterFluxoVigenteEmProducaoAsync(projetoId, ct) is not { } fluxo)
                return;
            var aplicacao = await aplicacoes.ObterAsync(fluxo.AplicacaoId, ct);
            var projeto = (await projetos.ProjetosDaAplicacaoAsync(fluxo.AplicacaoId, ct)).FirstOrDefault(p => p.Id == projetoId);
            if (aplicacao is null || projeto is null)
            {
                Incompleta(projetoId, "o contexto do GitLab não resolve");
                return;
            }

            // Antes de ler: a linha alterada depois disso não é comparada com um arquivo que pode ser anterior a ela.
            var inicio = relogio.GetUtcNow().UtcDateTime;
            var reais = new List<IReadOnlyDictionary<string, bool>>();
            var locais = (await destinos.ListarAsync(projetoId, AmbienteDeploy.Producao, ct)).Select(d => Local(projeto.Caminho, d.Configuracao)).Distinct();
            foreach (var (repositorio, branch, overlay) in locais)
            {
                if (repositorio.Length == 0)
                {
                    Incompleta(projetoId, "Deploy:Repositorio não configurado");
                    return;
                }

                var arquivo = await gitlab.ObterArquivoDoRepositorioAsync(aplicacao.GrupoGitLabCaminho, repositorio, $"{overlay}/{ArquivoDeFlags}", branch, ct);
                if (!arquivo.IsSuccess)
                {
                    Incompleta(projetoId, arquivo.Errors[0].Code);
                    return;
                }

                // Sem features.env o overlay não tem flag ligado; sem o overlay (caminho errado ou sem acesso) não há o que comparar.
                if (arquivo.Value is null)
                {
                    var overlayExiste = await gitlab.ObterArquivoDoRepositorioAsync(
                        aplicacao.GrupoGitLabCaminho, repositorio, $"{overlay}/{ArquivoDoOverlay}", branch, ct);
                    if (!overlayExiste.IsSuccess || overlayExiste.Value is null)
                    {
                        Incompleta(projetoId, "o overlay de produção não foi encontrado no repositório de deploy");
                        return;
                    }
                }

                var real = FlagsReais.Interpretar(arquivo.Value ?? string.Empty);
                if (!real.IsSuccess)
                {
                    Incompleta(projetoId, real.Errors[0].Code);
                    return;
                }

                reais.Add(real.Value);
            }

            // Sem Destino o deploy é pulado: nada foi publicado para comparar.
            if (reais.Count == 0)
                return;

            await CompararAsync(fluxo.AplicacaoId, projetoId, reais, inicio, ct);
            await uow.SaveChangesAsync();
        }

        // Mesma convenção do template-ci (deploy/kubernetes.yml); o Destino pode sobrepor repositório, branch e pasta.
        private (string Repositorio, string Branch, string Overlay) Local(string caminhoDoProjeto, IReadOnlyDictionary<string, string> configuracao)
        {
            var partes = caminhoDoProjeto.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var nome = partes[^1];
            var dominio = partes.Length > 1 ? partes[^2] : string.Empty;
            var app = nome.StartsWith($"{dominio}-", StringComparison.Ordinal) ? nome[(dominio.Length + 1)..] : nome;
            string Valor(string chave, string padrao)
                => configuracao.TryGetValue(chave, out var valor) && !string.IsNullOrWhiteSpace(valor) ? valor.Trim() : padrao;

            var pasta = Valor("DEPLOY_OVERLAY_DIR", $"apps/{dominio}/{app}/overlays").TrimEnd('/');
            return (Valor("DEPLOY_REPO", opcoes.RepositorioDeDeploy), Valor("DEPLOY_BRANCH", opcoes.BranchDeDeploy), $"{pasta}/{AmbienteNoOverlay}");
        }

        private async Task CompararAsync(
            long aplicacaoId, long projetoId, IReadOnlyList<IReadOnlyDictionary<string, bool>> reais, DateTime inicio, CancellationToken ct)
        {
            foreach (var linha in await liberacoes.ListarFlagsParaLeituraAsync(projetoId, ct))
            {
                // Pipeline de aplicação em curso: o banco já tem a intenção e o cluster ainda não.
                if (linha.Estado == EstadoDoFlag.Aplicando || linha.AtualizadoEm > inicio)
                    continue;

                // Vários Destinos: basta um diferente do banco para divergir.
                var valores = reais.Select(r => FlagsReais.Valor(r, linha.CodigoFatia)).ToList();
                var diverge = valores.Any(v => FlagsReais.Diverge(linha.Ligado, v));
                var valorReal = diverge ? valores.First(v => FlagsReais.Diverge(linha.Ligado, v)) : valores[0];
                var aberta = await liberacoes.ObterDivergenciaAbertaAsync(projetoId, linha.CodigoFatia, ct);
                var esperado = linha.Ligado ? ValorDoFlag.Ligado : ValorDoFlag.Desligado;
                var dados = new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Liberacao, OrigemAuditoria.Bot, ObjetoCodigo: linha.CodigoFatia,
                    Verbo: diverge ? "detectou divergência do flag em produção" : "resolveu a divergência do flag em produção");

                if (diverge && aberta is null)
                {
                    var divergencia = DivergenciaDeFlagEntity.Criar(projetoId, linha.CodigoFatia, esperado, valorReal, inicio);
                    await liberacoes.AdicionarDivergenciaAsync(divergencia, ct);
                    auditoria.Registrar("DivergenciaDeFlag", divergencia.PublicId, AcaoAuditoria.Criou, null,
                        new { projeto = projetoId, fatia = divergencia.CodigoFatia, esperado = esperado.ToString(), real = valorReal.ToString() }, dados);
                    log.LogWarning("Divergência de flag em produção: Projeto {Projeto}, Fatia {Fatia}, banco {Esperado}, cluster {Real}.",
                        projetoId, divergencia.CodigoFatia, esperado, valorReal);
                }
                else if (!diverge && aberta is not null)
                {
                    aberta.Resolver(inicio);
                    auditoria.Registrar("DivergenciaDeFlag", aberta.PublicId, AcaoAuditoria.Alterou, new { resolvida = false }, new { resolvida = true }, dados);
                    log.LogInformation("Divergência de flag resolvida: Projeto {Projeto}, Fatia {Fatia}.", projetoId, aberta.CodigoFatia);
                }
            }
        }

        // Leitura que não conseguiu o estado real: só registra; a próxima passada tenta de novo. Nada de divergência.
        private void Incompleta(long projetoId, string motivo)
            => log.LogWarning("{Codigo}: Projeto {Projeto} ({Motivo}); tenta de novo na próxima passada.", CodigoIncompleta, projetoId, motivo);
    }
}
