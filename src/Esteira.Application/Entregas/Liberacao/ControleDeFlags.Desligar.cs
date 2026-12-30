using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Liberacao
{
    public static class FlagErros
    {
        public static readonly Erro MotivoObrigatorio = new("flag.motivo-obrigatorio", "Informe o motivo de desligar o flag.", TipoErro.Validation);

        public static readonly Erro MotivoInvalido = new("flag.motivo-invalido", "O motivo de desligar o flag deve ter de 10 a 2000 caracteres.", TipoErro.Validation);

        public static Erro NaoEstaLigada(string codigo) => new("flag.nao-esta-ligada", $"O flag da Fatia {codigo} não está ligado.", TipoErro.Conflict);

        public static Erro SemEstado(string codigo) => new("flag.sem-estado", $"A Fatia {codigo} não tem estado de flag em produção para reaplicar.", TipoErro.Conflict);

        public static Erro DependenteLigada(string codigo, string dependente, string projeto) => new("flag.dependente-ligada",
            $"Desligue antes a Fatia {codigo} no Projeto {dependente}: ele depende do Projeto {projeto}, onde ela seria desligada.", TipoErro.Conflict);
    }

    // E7.4: Desligar e Reaplicar o flag de produção da Fatia. Dentro da transação de quem chama (que confirma ou desfaz): só muda entidades e
    // grava as Ações AplicarFlags (o consumer recebe a primeira; a seguinte espera a anterior confirmar, como na Liberar).
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> DesligarAsync(string codigoFatia, string? motivo, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            ConferirDependenciasDeDesligarEReaplicar();

            if (string.IsNullOrWhiteSpace(motivo))
                return Result.Falha(FlagErros.MotivoObrigatorio);
            if (motivo.Trim() is not { Length: >= 10 and <= 2000 })
                return Result.Falha(FlagErros.MotivoInvalido);

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
            if (liberacao is null)
                return Result.Falha(FlagErros.NaoEstaLigada(codigo));

            var pode = liberacao.PodeDesligar();
            if (!pode.IsSuccess)
                return pode;

            var entrega = await liberacoes.ObterEntregaAsync(liberacao.EntregaId, cancellationToken);
            if (entrega is null)
                return Result.Falha(FlagErros.NaoEstaLigada(codigo));

            var emRollback = await ConferirProjetoEmRollbackAsync(entrega, [codigo], cancellationToken);
            if (!emRollback.IsSuccess)
                return emRollback;

            var (arestas, nomes, daEsteira) = await ProjetosDaFatiaAsync(contexto.AplicacaoId, cancellationToken);
            var linhas = (await LinhasDaFatiaAsync(entrega, codigo, daEsteira, cancellationToken)).Where(l => l.Linha.Ligado).ToList();
            if (linhas.Count == 0)
                return Result.Falha(FlagErros.NaoEstaLigada(codigo));

            // ADR-0029: quem desliga escolhe o Projeto, inclusive só a API; o outro continua ligado.
            var restaLigado = false;
            if (contexto.SoNoProjeto is { } soNele)
            {
                var id = (await projetos!.ProjetosDaAplicacaoAsync(contexto.AplicacaoId, cancellationToken)).FirstOrDefault(p => p.PublicId == soNele)?.Id;
                restaLigado = linhas.Any(l => l.Linha.ProjetoId != id);
                linhas = linhas.Where(l => l.Linha.ProjetoId == id).ToList();
                if (linhas.Count == 0)
                    return Result.Falha(FlagErros.NaoEstaLigada(codigo));
            }

            foreach (var (_, linha) in linhas)
            {
                var livre = linha.PodeComandar();
                if (!livre.IsSuccess)
                    return livre;
            }

            // Trava inversa: o Projeto de que outro depende só desliga a Fatia se o dependente não a deixa ligada (ou a desliga junto, nesta mesma chamada).
            // Quando a pessoa escolhe o Projeto, a trava não vale (ADR-0029).
            var desligando = linhas.Select(l => l.Linha.ProjetoId).ToHashSet();
            foreach (var (_, linha) in contexto.SoNoProjeto is null ? linhas : [])
                foreach (var dependente in arestas.Where(a => a.DependeDeProjetoId == linha.ProjetoId && !desligando.Contains(a.ProjetoId)).Select(a => a.ProjetoId))
                    if (await liberacoes.ObterFlagAsync(dependente, codigo, cancellationToken) is { Ligado: true })
                        return Result.Falha(FlagErros.DependenteLigada(codigo, nomes.GetValueOrDefault(dependente, dependente.ToString()), nomes.GetValueOrDefault(linha.ProjetoId, linha.ProjetoId.ToString())));

            // Daqui em diante grava (o chamador confirma a transação).
            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var (_, linha) in linhas)
            {
                var desligada = linha.Desligar(contexto.Sub, agora);
                if (!desligada.IsSuccess)
                    return desligada;
            }

            var voltou = liberacao.Desligar(restaLigado);
            if (!voltou.IsSuccess)
                return voltou;

            // O dependente sai primeiro: a Ação do Projeto de que ele depende espera a dele.
            var inversas = arestas.Select(a => (ProjetoId: a.DependeDeProjetoId, DependeDeProjetoId: a.ProjetoId)).ToList();
            var pedidas = await PedirAcoesAsync(contexto, [.. linhas.Select(l => (l.Fluxo, new AlvoDeFlag(codigo, l.Linha.ProjetoId)))], inversas, agora, cancellationToken, TipoAcaoBot.AplicarFlags);
            if (!pedidas.IsSuccess)
                return pedidas;

            var daEntrega = await liberacoes.ListarDaEntregaAsync(entrega.Id, cancellationToken);
            entrega.EncerrarSeConcluida([.. daEntrega.Where(l => l.DecididaEm is not null && !l.LiberadaDepois).Select(l => l.Estado)]);

            auditoria!.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null, new { fatia = codigo, motivo },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "desligou o flag em produção", ObjetoCodigo: codigo, Motivo: motivo.Trim()));
            return Result.Sucesso();
        }

        public async Task<Result> ReaplicarAsync(string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            ConferirDependenciasDeDesligarEReaplicar();

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
            var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, cancellationToken);
            if (liberacao is null || entrega is null || liberacao.SemFlag)
                return Result.Falha(FlagErros.SemEstado(codigo));

            var emRollback = await ConferirProjetoEmRollbackAsync(entrega, [codigo], cancellationToken);
            if (!emRollback.IsSuccess)
                return emRollback;

            // Fatia que falhou ao liberar: reaplicar é reexecutar a Liberação (as Ações Liberar, tentativa +1).
            if (liberacao.Estado == EstadoLiberacao.FalhaAoLiberar)
                return await ReexecutarLiberacaoAsync(entrega, codigo, contexto, cancellationToken);

            var (arestas, _, daEsteira) = await ProjetosDaFatiaAsync(contexto.AplicacaoId, cancellationToken);
            var linhas = await LinhasDaFatiaAsync(entrega, codigo, daEsteira, cancellationToken);
            if (linhas.Count == 0)
                return Result.Falha(FlagErros.SemEstado(codigo));

            foreach (var (_, linha) in linhas)
            {
                var livre = linha.PodeComandar();
                if (!livre.IsSuccess)
                    return livre;
            }

            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var (_, linha) in linhas)
            {
                var reaplicada = linha.Reaplicar(contexto.Sub, agora);
                if (!reaplicada.IsSuccess)
                    return reaplicada;
            }

            // Ligar: a api (de que outros dependem) primeiro; desligar: o dependente primeiro.
            var ordem = linhas.Any(l => l.Linha.Ligado) ? arestas : [.. arestas.Select(a => (ProjetoId: a.DependeDeProjetoId, DependeDeProjetoId: a.ProjetoId))];
            var pedidas = await PedirAcoesAsync(contexto, [.. linhas.Select(l => (l.Fluxo, new AlvoDeFlag(codigo, l.Linha.ProjetoId)))], ordem, agora, cancellationToken, TipoAcaoBot.AplicarFlags);
            if (!pedidas.IsSuccess)
                return pedidas;

            auditoria!.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null, new { fatia = codigo },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "reaplicou o flag em produção", ObjetoCodigo: codigo));
            return Result.Sucesso();
        }

        private void ConferirDependenciasDeDesligarEReaplicar()
        {
            if (projetos is null || acoes is null || uow is null || auditoria is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências de Desligar e Reaplicar.");
        }

        // Dependências entre Projetos (sem o Projeto da própria Esteira, ADR-0025) e os nomes, para a mensagem da trava.
        private async Task<(List<(long ProjetoId, long DependeDeProjetoId)> Arestas, Dictionary<long, string> Nomes, HashSet<long> DaEsteira)> ProjetosDaFatiaAsync(
            long aplicacaoId, CancellationToken ct)
        {
            var projetosDaAplicacao = await projetos!.ProjetosDaAplicacaoAsync(aplicacaoId, ct);
            var daEsteira = projetosDaAplicacao.Where(p => p.DaPropriaEsteira).Select(p => p.Id).ToHashSet();
            var arestas = (await projetos.DependenciasDaAplicacaoAsync(aplicacaoId, ct))
                .Where(d => !daEsteira.Contains(d.ProjetoId) && !daEsteira.Contains(d.DependeDeProjetoId))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
            return (arestas, projetosDaAplicacao.ToDictionary(p => p.Id, p => p.Nome), daEsteira);
        }

        // Os Fluxos vivos da Entrega que levam a Fatia com flag (fora o Projeto da própria Esteira) e a linha de flag de cada um (só as que existem).
        private async Task<List<(FluxoEntity Fluxo, FlagDoAmbienteEntity Linha)>> LinhasDaFatiaAsync(
            EntregaEntity entrega, string codigo, HashSet<long> daEsteira, CancellationToken ct)
        {
            var linhas = new List<(FluxoEntity, FlagDoAmbienteEntity)>();
            foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && !daEsteira.Contains(f.ProjetoId) && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag)))
                if (await liberacoes.ObterFlagAsync(fluxo.ProjetoId, codigo, ct) is { } linha)
                    linhas.Add((fluxo, linha));

            return linhas;
        }
    }
}
