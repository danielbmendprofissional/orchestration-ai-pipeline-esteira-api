using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7b.2: Liberar depois. Dentro da transação de quem chama (que confirma ou desfaz): valida tudo antes de gravar. Não muda o estado da Entrega
    // de origem (já concluída pela decisão da E7); o fim da pipeline `flag` leva a Fatia a liberada ou falha-ao-liberar.
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> LiberarDepoisAsync(string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            if (projetos is null || acoes is null || uow is null || auditoria is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências de Liberar depois.");

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
            var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, cancellationToken);
            if (liberacao is null || entrega is null)
                return Result.Falha(new Erro("liberacao.fatia-nao-aguarda", $"A Fatia {codigo} não está aguardando liberação.", TipoErro.Conflict));

            // Sem a decisão da Liberação da E7 a Fatia ainda é candidata a ela (com smoke/ZAP): liberar aqui a pularia.
            if (entrega.LiberacaoDecididaEm is null)
                return Result.Falha(LiberacaoErros.EntregaSemDecisao);

            var pode = liberacao.PodeLiberarDepois();
            if (!pode.IsSuccess)
                return pode;

            // Mesma regra da E7: quem abriu a Entrega de origem não libera; o MOR libera, marcado como autoaprovação e com motivo.
            var autoaprovacao = entrega.AbertaPorPessoaId == contexto.PessoaId;
            var motivo = contexto.MotivoAutoaprovacao?.Trim();
            if (autoaprovacao)
            {
                if (!contexto.EhMor)
                    return Result.Falha(LiberacaoErros.QuemAbriuNaoLibera);
                if (motivo is not { Length: >= 10 and <= 2000 })
                    return Result.Falha(LiberacaoErros.MotivoInvalido);
            }

            var (arestas, nomes, daEsteira) = await ProjetosDaFatiaAsync(contexto.AplicacaoId, cancellationToken);
            var alvos = entrega.Fluxos
                .Where(f => f.Vivo && !daEsteira.Contains(f.ProjetoId) && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag))
                .Select(f => (Fluxo: f, Alvo: new AlvoDeFlag(codigo, f.ProjetoId)))
                .ToList();

            // ADR-0029: na Liberada em parte, só liga o que ficou para depois.
            if (liberacao.Estado == EstadoLiberacao.LiberadaEmParte)
            {
                var pendentes = new List<(FluxoEntity Fluxo, AlvoDeFlag Alvo)>();
                foreach (var item in alvos)
                    if (await liberacoes.ObterFlagAsync(item.Alvo.ProjetoId, codigo, cancellationToken) is not { Ligado: true })
                        pendentes.Add(item);
                alvos = pendentes;
            }

            var existentes = new Dictionary<long, FlagDoAmbienteEntity>();
            foreach (var (_, alvo) in alvos)
                if (await liberacoes.ObterFlagAsync(alvo.ProjetoId, codigo, cancellationToken) is { } linha)
                {
                    var livre = linha.PodeComandar();
                    if (!livre.IsSuccess)
                        return livre;
                    existentes[alvo.ProjetoId] = linha;
                }

            var flagsDasDependencias = new List<FlagDoAmbienteEntity>();
            foreach (var (_, alvo) in alvos)
                foreach (var dep in arestas.Where(a => a.ProjetoId == alvo.ProjetoId).Select(a => a.DependeDeProjetoId))
                    if (await liberacoes.ObterFlagAsync(dep, codigo, cancellationToken) is { } linha)
                        flagsDasDependencias.Add(linha);

            var trava = TravaDeDependenciaDeFlag.Validar(
                [.. alvos.Select(a => a.Alvo)], arestas, flagsDasDependencias, id => nomes.GetValueOrDefault(id, id.ToString()));
            if (!trava.IsSuccess)
                return trava;

            // Daqui em diante grava (o chamador confirma a transação).
            var agora = relogio.GetUtcNow().UtcDateTime;
            var decidida = liberacao.LiberarDepois(contexto.Sub, contexto.Nome, agora, autoaprovacao, motivo);
            if (!decidida.IsSuccess)
                return decidida;

            foreach (var (_, alvo) in alvos)
            {
                if (existentes.TryGetValue(alvo.ProjetoId, out var flag))
                {
                    var ligou = flag.Ligar(contexto.Sub, agora);
                    if (!ligou.IsSuccess)
                        return ligou;
                }
                else
                    await liberacoes.AdicionarFlagAsync(FlagDoAmbienteEntity.Criar(alvo.ProjetoId, codigo, true, contexto.Sub, agora), cancellationToken);
            }

            if (alvos.Count == 0)
            {
                var liberada = liberacao.MarcarLiberada(agora);
                if (!liberada.IsSuccess)
                    return liberada;
            }
            else
            {
                var pedidas = await PedirAcoesAsync(contexto, alvos, arestas, agora, cancellationToken, TipoAcaoBot.AplicarFlags);
                if (!pedidas.IsSuccess)
                    return pedidas;
            }

            auditoria.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null,
                new { fatia = codigo, entregaDeOrigem = entrega.PublicId, autoaprovacao, motivo = autoaprovacao ? motivo : null },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "liberou depois, sem smoke nem ZAP", ObjetoCodigo: codigo, Motivo: autoaprovacao ? motivo : null, Autoaprovacao: autoaprovacao));
            return Result.Sucesso();
        }
    }
}
