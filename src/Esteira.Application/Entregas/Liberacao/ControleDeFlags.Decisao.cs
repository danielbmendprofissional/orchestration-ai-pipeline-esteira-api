using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Liberacao
{
    public static class LiberacaoErros
    {
        public static readonly Erro CorpoInvalido = new("liberacao.corpo-invalido", "Informe a lista de Fatias a liberar (pode ser vazia).", TipoErro.Failure);

        public static readonly Erro ReexecucaoInvalida = new(
            "liberacao.reexecucao-invalida", "Só se reexecuta a Liberação de uma Fatia com falha ao liberar nesta Entrega.", TipoErro.Conflict);

        public static readonly Erro Conflito = new(
            "liberacao.conflito", "Outra decisão aconteceu agora sobre esta Entrega ou estes flags; recarregue e tente de novo.", TipoErro.Conflict);

        public static readonly Erro EntregaSemDecisao = new(
            "liberacao.fatia-nao-aguarda", "A Entrega desta Fatia ainda não teve a decisão da Liberação; decida pela tela da Entrega.", TipoErro.Conflict);

        public static readonly Erro QuemAbriuNaoLibera = new(
            "aprovacao.quem-abriu-nao-decide", "Quem abriu a Entrega não libera as Fatias dela.", TipoErro.Forbidden);

        public static readonly Erro MotivoInvalido = new(
            "liberacao.motivo-invalido", "A autoaprovação exige um motivo de 10 a 2000 caracteres.", TipoErro.Failure);

        public static readonly Erro SoOFrontFica = new(
            "liberacao.so-o-front-pode-ficar", "Só o front pode ficar para depois, e com a API liberada junto.", TipoErro.Failure);

        public static Erro FatiaInvalida(string codigo) => new(
            "liberacao.fatia-invalida", $"A Fatia {codigo} não está aguardando liberação nesta Entrega ou não tem flag.", TipoErro.Failure);

        public static Erro FluxosIncompletos(string codigo) => new(
            "liberacao.fluxos-incompletos", $"A Fatia {codigo} ainda tem Fluxo fora da produção; só se libera com todos os Fluxos publicados.", TipoErro.Conflict);
    }

    // E7.2: a decisão da Liberação. Valida tudo antes de mudar qualquer coisa (quem chama desfaz a transação se falhar).
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> DecidirLiberacaoAsync(
            EntregaEntity entrega, IReadOnlyList<string> fatias, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            if (projetos is null || acoes is null || notas is null || uow is null || auditoria is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências da decisão da Liberação.");

            var emRollback = await ConferirProjetoEmRollbackAsync(entrega, fatias, cancellationToken);
            if (!emRollback.IsSuccess)
                return emRollback;

            // Regra da E3: quem abriu o Fluxo (a Entrega) não libera; o MOR libera, marcado como autoaprovação e com motivo.
            var autoaprovacao = entrega.AbertaPorPessoaId == contexto.PessoaId;
            var motivo = contexto.MotivoAutoaprovacao?.Trim();
            if (autoaprovacao)
            {
                if (!contexto.EhMor)
                    return Result.Falha(LiberacaoErros.QuemAbriuNaoLibera);
                if (motivo is not { Length: >= 10 and <= 2000 })
                    return Result.Falha(LiberacaoErros.MotivoInvalido);
            }

            var agora = relogio.GetUtcNow().UtcDateTime;
            var codigos = fatias.Select(f => (f ?? string.Empty).Trim().ToUpperInvariant()).Distinct().ToList();
            var vivos = entrega.Fluxos.Where(f => f.Vivo).ToList();

            // Fatia api + frontend com Fluxo fora da produção: só vale enquanto a decisão cabe (decidida é decidida).
            if (entrega.LiberacaoDecididaEm is null)
            {
                foreach (var codigo in codigos)
                {
                    var daFatia = vivos.Where(f => f.Fatias.Any(x => x.CodigoFatia == codigo)).ToList();
                    if (daFatia.Count > 1 && daFatia.Any(f => f.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido))
                        return Result.Falha(LiberacaoErros.FluxosIncompletos(codigo));
                }
            }

            var pode = entrega.PodeDecidirLiberacao();
            if (!pode.IsSuccess)
                return pode;

            var liberacaoDe = new Dictionary<string, LiberacaoDaFatiaEntity>(StringComparer.Ordinal);
            foreach (var codigo in codigos)
            {
                var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
                if (liberacao is null || liberacao.EntregaId != entrega.Id || !liberacao.PodeSerDecidida)
                    return Result.Falha(LiberacaoErros.FatiaInvalida(codigo));
                liberacaoDe[codigo] = liberacao;
            }

            // Onde cada Fatia ligará o flag: um alvo por (Fatia, Projeto) dos Fluxos vivos que a levam com flag.
            var alvos = codigos
                .SelectMany(c => vivos.Where(f => f.Fatias.Any(x => x.CodigoFatia == c && x.ComFlag)).Select(f => (Fluxo: f, Alvo: new AlvoDeFlag(c, f.ProjetoId))))
                .ToList();
            var projetosDaAplicacao = await projetos.ProjetosDaAplicacaoAsync(contexto.AplicacaoId, cancellationToken);
            // ADR-0025: o Projeto da própria Esteira (ESTEIRA_FALLBACK) fica fora do controle de flag: sem linha de flag, sem Ação, sem trava.
            var daEsteira = projetosDaAplicacao.Where(p => p.DaPropriaEsteira).Select(p => p.Id).ToHashSet();
            var arestas = (await projetos.DependenciasDaAplicacaoAsync(contexto.AplicacaoId, cancellationToken))
                .Where(d => !daEsteira.Contains(d.ProjetoId) && !daEsteira.Contains(d.DependeDeProjetoId))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
            var nomes = projetosDaAplicacao.ToDictionary(p => p.Id, p => p.Nome);
            var controlados = alvos.Where(a => !daEsteira.Contains(a.Alvo.ProjetoId)).ToList();

            // ADR-0029: só fica para depois o Projeto que depende de outro liberado agora na mesma Fatia (o front, da API).
            var publicos = projetosDaAplicacao.ToDictionary(p => p.Id, p => p.PublicId);
            var pedidos = (contexto.Retidos ?? []).Select(r => (Fatia: (r.Fatia ?? string.Empty).Trim().ToUpperInvariant(), r.ProjetoId)).ToHashSet();
            var retidos = controlados.Where(a => pedidos.Contains((a.Alvo.CodigoFatia, publicos.GetValueOrDefault(a.Alvo.ProjetoId)))).ToList();
            var ligam = controlados.Except(retidos).ToList();
            if (retidos.Count != pedidos.Count || retidos.Any(r => !ligam.Any(l => l.Alvo.CodigoFatia == r.Alvo.CodigoFatia
                && arestas.Any(a => a.ProjetoId == r.Alvo.ProjetoId && a.DependeDeProjetoId == l.Alvo.ProjetoId))))
                return Result.Falha(LiberacaoErros.SoOFrontFica);

            var flagsDasDependencias = new List<FlagDoAmbienteEntity>();
            foreach (var (_, alvo) in ligam)
                foreach (var dep in arestas.Where(a => a.ProjetoId == alvo.ProjetoId).Select(a => a.DependeDeProjetoId))
                    if (await liberacoes.ObterFlagAsync(dep, alvo.CodigoFatia, cancellationToken) is { } linha)
                        flagsDasDependencias.Add(linha);

            var trava = TravaDeDependenciaDeFlag.Validar(
                [.. ligam.Select(a => a.Alvo)], arestas, flagsDasDependencias, id => nomes.GetValueOrDefault(id, id.ToString()));
            if (!trava.IsSuccess)
                return trava;

            // Daqui em diante grava (o chamador confirma a transação).
            var decisao = entrega.RegistrarDecisaoDeLiberacao(contexto.Sub, agora);
            if (!decisao.IsSuccess)
                return decisao;

            foreach (var liberacao in liberacaoDe.Values)
            {
                var decidida = liberacao.Decidir(contexto.Sub, contexto.Nome, agora, autoaprovacao, motivo);
                if (!decidida.IsSuccess)
                    return decidida;
            }

            foreach (var (fluxo, alvo) in alvos)
            {
                var nota = await notas.ObterPorCodigoAsync(fluxo.Id, alvo.CodigoFatia, cancellationToken);
                nota?.Travar(agora);
            }

            foreach (var (_, alvo) in retidos)
                if (await liberacoes.ObterFlagAsync(alvo.ProjetoId, alvo.CodigoFatia, cancellationToken) is null)
                    await liberacoes.AdicionarFlagAsync(FlagDoAmbienteEntity.CriarRetido(alvo.ProjetoId, alvo.CodigoFatia, contexto.Sub, agora), cancellationToken);

            foreach (var (_, alvo) in ligam)
            {
                var flag = await liberacoes.ObterFlagAsync(alvo.ProjetoId, alvo.CodigoFatia, cancellationToken);
                if (flag is null)
                    await liberacoes.AdicionarFlagAsync(FlagDoAmbienteEntity.Criar(alvo.ProjetoId, alvo.CodigoFatia, true, contexto.Sub, agora), cancellationToken);
                else
                {
                    var ligou = flag.Ligar(contexto.Sub, agora);
                    if (!ligou.IsSuccess)
                        return ligou;
                }
            }

            // Fatia que só passa pelo Projeto da própria Esteira não tem pipeline a esperar: fica liberada na decisão.
            foreach (var (codigo, liberacao) in liberacaoDe)
                if (!controlados.Any(a => a.Alvo.CodigoFatia == codigo))
                {
                    var liberada = liberacao.MarcarLiberada(agora);
                    if (!liberada.IsSuccess)
                        return liberada;
                }

            var pedidas = await PedirAcoesAsync(contexto, ligam, arestas, agora, cancellationToken);
            if (!pedidas.IsSuccess)
                return pedidas;

            entrega.EncerrarSeConcluida([.. liberacaoDe.Values.Select(l => l.Estado)]);

            auditoria.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null,
                new { fatias = codigos, ficaramParaDepois = retidos.Select(r => $"{r.Alvo.CodigoFatia}:{nomes.GetValueOrDefault(r.Alvo.ProjetoId)}").ToList(), autoaprovacao, motivo = autoaprovacao ? motivo : null, semFatias = codigos.Count == 0 },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: codigos.Count == 0 ? "concluiu a Entrega sem liberar Fatias" : "decidiu a Liberação",
                    ObjetoCodigo: string.Join(',', codigos), Motivo: autoaprovacao ? motivo : null, Autoaprovacao: autoaprovacao));
            return Result.Sucesso();
        }

        // Uma Ação Liberar por Projeto com Fatia selecionada, em níveis pela dependência entre Projetos: a do dependente guarda a Ação de que
        // depende (a mais profunda) e só a(s) sem dependência vão à fila agora; o consumer pede a seguinte quando a anterior confirma.
        internal async Task<Result> PedirAcoesAsync(
            ContextoDaLiberacao contexto, List<(FluxoEntity Fluxo, AlvoDeFlag Alvo)> alvos, List<(long ProjetoId, long DependeDeProjetoId)> arestas,
            DateTime agora, CancellationToken ct, TipoAcaoBot tipo = TipoAcaoBot.Liberar)
        {
            var porProjeto = alvos.GroupBy(a => a.Alvo.ProjetoId).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.ToList());
            var nivel = new Dictionary<long, int>();
            int Nivel(long projeto) => nivel.TryGetValue(projeto, out var n) ? n : nivel[projeto] =
                arestas.Where(a => a.ProjetoId == projeto && porProjeto.ContainsKey(a.DependeDeProjetoId)).Select(a => Nivel(a.DependeDeProjetoId) + 1).DefaultIfEmpty(0).Max();

            // A Ação guarda uma só dependência. Se algum Projeto depende de 2+ selecionados, as Ações viram uma cadeia na ordem (nível, Projeto):
            // cada uma espera a anterior, e a espera por todas as dependências fica transitiva.
            var serializar = porProjeto.Keys.Any(p => arestas.Count(a => a.ProjetoId == p && porProjeto.ContainsKey(a.DependeDeProjetoId)) >= 2);
            AcaoBotEntity? anterior = null;
            var criadas = new Dictionary<long, AcaoBotEntity>();
            foreach (var grupoDeNivel in porProjeto.Keys.GroupBy(Nivel).OrderBy(g => g.Key))
            {
                foreach (var projetoId in grupoDeNivel.OrderBy(p => p))
                {
                    var itens = porProjeto[projetoId];
                    var dependencia = serializar ? anterior : arestas.Where(a => a.ProjetoId == projetoId && criadas.ContainsKey(a.DependeDeProjetoId))
                        .Select(a => criadas[a.DependeDeProjetoId]).OrderByDescending(a => nivel[a.ProjetoId]).ThenBy(a => a.ProjetoId).FirstOrDefault();
                    var lista = string.Join(',', itens.Select(i => i.Alvo.CodigoFatia).OrderBy(c => c, StringComparer.Ordinal));

                    // Chave <app>:<fluxo>:liberar:producao:<tentativa>: a Reexecução pega a primeira tentativa livre (a decisão cai sempre na 0).
                    var tentativa = 0;
                    while (await acoes!.ObterPorChaveAsync(
                        AcaoBotEntity.MontarChaveDeFluxo(contexto.AplicacaoId, itens[0].Fluxo.Id, tipo, AmbienteDeploy.Producao, tentativa), ct) is not null)
                        tentativa++;

                    var acao = AcaoBotEntity.CriarDeFluxo(
                        contexto.AplicacaoId, projetoId, itens[0].Fluxo.Id, tipo, AmbienteDeploy.Producao, tentativa,
                        contexto.PessoaId, agora, lista, dependeDeAcaoId: dependencia?.Id);
                    if (!acao.IsSuccess)
                        return Result.Falha([.. acao.Errors]);

                    await acoes!.AdicionarAsync(acao.Value, ct);
                    criadas[projetoId] = acao.Value;
                    anterior = acao.Value;
                    if (dependencia is null)
                        await publicador!.Publish(
                            new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(tipo), string.Empty, acao.Value.ChaveIdempotencia), ct);

                    // Cadeia: a próxima aponta para o Id desta, que o banco só dá no SaveChanges.
                    if (serializar && criadas.Count < porProjeto.Count)
                        await uow!.SaveChangesAsync();
                }

                // A Ação seguinte aponta para o Id desta: o banco o dá no SaveChanges, ainda dentro da transação de quem chamou.
                if (!serializar && grupoDeNivel.Key < nivel.Values.DefaultIfEmpty(0).Max())
                    await uow!.SaveChangesAsync();
            }

            return Result.Sucesso();
        }
    }
}
