using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // Persistidos como texto em kebab-case (abertura, nao-iniciado). O enum cresce com as fatias que decidem
    // os demais estados (bloqueada, cancelado: E2/E3/E6).
    public enum EtapaDoFluxo { Abertura, Qa, Hml, Prd }

    public enum EstadoEtapa { NaoIniciado, Executando, AguardandoAprovacao, Concluido, Pulada, Falhou, Bloqueada, Reprovada }

    // Uma Etapa de um Fluxo (E1b). Só os métodos nomeados abaixo mudam o Estado, e recusam transição fora da tabela
    // (spec 02-tela-da-entrega.md, "Backend"). Quem chama (esteira-abrir, webhook) trata a recusa como no-op: a Etapa é só exibição.
    // E2/E3/E4 gravam novos estados pelo mesmo padrão, sem mudar o modelo.
    public sealed class EtapaFluxoEntity : EntityBase
    {
        private EtapaFluxoEntity() { }

        internal EtapaFluxoEntity(EtapaDoFluxo etapa, EstadoEtapa estado, DateTime em)
        {
            Etapa = etapa;
            Estado = estado;
            UltimoEventoEm = em;
            AtualizadaEm = em;
        }

        public long FluxoId { get; private set; }
        public EtapaDoFluxo Etapa { get; private set; }
        public EstadoEtapa Estado { get; private set; }
        // Nulo até o esteira-abrir informar o pipeline_id; o webhook só casa por ele.
        public long? PipelineGitLabId { get; private set; }
        public string? CodigoFalha { get; private set; }
        public string? PuladaPor { get; private set; }
        public string? PuladaMotivo { get; private set; }
        // E3: quem aprovou, reprovou ou confirmou; nulos até a decisão.
        public string? DecididaPorSub { get; private set; }
        public string? DecididaPorNome { get; private set; }
        public DateTime? DecididaEm { get; private set; }
        public string? MotivoDaDecisao { get; private set; }
        public bool Autoaprovacao { get; private set; }
        // E4: sobe a cada Reexecutar; compõe a chave de idempotência da Ação do bot.
        public int TentativasDeDisparo { get; private set; }
        // Só na prd: o Publicador confirmou, o bot ainda não executou.
        public DateTime? ConfirmadaEm { get; private set; }
        // Data do último evento aplicado: evento mais velho que isto é descartado.
        public DateTime UltimoEventoEm { get; private set; }
        public DateTime AtualizadaEm { get; private set; }

        // esteira-abrir aceito: nao-iniciado, falhou, bloqueada (reexecucao depois da correcao), executando ou aguardando-aprovacao -> executando.
        public Result IniciarExecucao(long? pipelineId, DateTime em)
        {
            if (Estado is not (EstadoEtapa.NaoIniciado or EstadoEtapa.Falhou or EstadoEtapa.Bloqueada or EstadoEtapa.Executando or EstadoEtapa.AguardandoAprovacao))
                return TransicaoInvalida();

            Estado = EstadoEtapa.Executando;
            PipelineGitLabId = pipelineId;
            CodigoFalha = null;
            Marcar(em);
            return Result.Sucesso();
        }

        // Gate/resultado (E2): executando ou aguardando-aprovacao -> bloqueada, guardando o motivo em CodigoFalha. Fora disso,
        // transicao invalida (no-op para quem chama). O webhook nao tira a Etapa daqui: so a reexecucao (IniciarExecucao).
        public Result Bloquear(string motivo, DateTime em)
        {
            if (Estado is not (EstadoEtapa.Executando or EstadoEtapa.AguardandoAprovacao))
                return TransicaoInvalida();

            Estado = EstadoEtapa.Bloqueada;
            CodigoFalha = motivo;
            Marcar(em);
            return Result.Sucesso();
        }

        public const string CodigoResultadoBloqueado = "resultado.bloqueado";

        // E2b: Exceção aprovada (ou lote) que deixa de exceder a Política depois do deploy: bloqueada por `resultado.bloqueado` -> aguardando-aprovacao,
        // sem reexecutar nada. Bloqueada por `gate.bloqueado` (antes do deploy) segue bloqueada até a reexecução; outro estado, recusa.
        public Result Desbloquear(DateTime em)
        {
            if (Estado != EstadoEtapa.Bloqueada || CodigoFalha != CodigoResultadoBloqueado)
                return TransicaoInvalida();

            Estado = EstadoEtapa.AguardandoAprovacao;
            CodigoFalha = null;
            Marcar(em);
            return Result.Sucesso();
        }

        // Atalho: nao-iniciado, executando, aguardando-aprovacao, bloqueada ou falhou -> pulada.
        public Result Pular(string por, string motivo, DateTime em)
        {
            if (Estado is not (EstadoEtapa.NaoIniciado or EstadoEtapa.Executando or EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Bloqueada or EstadoEtapa.Falhou))
                return TransicaoInvalida();

            Estado = EstadoEtapa.Pulada;
            PuladaPor = por;
            PuladaMotivo = motivo;
            Marcar(em);
            return Result.Sucesso();
        }

        // E3: Aprovador técnico aprova qa/hml aguardando-aprovacao. `abertaPorPessoaId` e `ehMor` vêm de quem chama; o MOR que abriu
        // a Entrega aprova como autoaprovação (motivo obrigatório).
        // E3c: no hotfix, `quemPediuId` (quem pediu o pedido) também não aprova; o MOR aprova como autoaprovação.
        public Result Aprovar(PessoaEntity pessoa, long abertaPorPessoaId, bool ehMor, string? motivo, DateTime em, long? quemPediuId = null)
        {
            if (Etapa is not (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml) || Estado != EstadoEtapa.AguardandoAprovacao)
                return EstadoInvalido();

            var erro = ValidarDecisao(pessoa, abertaPorPessoaId, ehMor, motivo, out var autoaprovacao, quemPediuId);
            if (erro is not null) return Result.Falha(erro);

            Estado = EstadoEtapa.Concluido;
            Registrar(pessoa, autoaprovacao, motivo, em);
            Marcar(em);
            return Result.Sucesso();
        }

        // E3: reprova qa/hml aguardando-aprovacao; motivo obrigatório; sem a restrição de quem abriu.
        public Result Reprovar(PessoaEntity pessoa, string motivo, DateTime em)
        {
            if (Etapa is not (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml) || Estado != EstadoEtapa.AguardandoAprovacao)
                return EstadoInvalido();
            if (!MotivoValido(motivo))
                return Result.Falha(CorpoInvalido());

            Estado = EstadoEtapa.Reprovada;
            Registrar(pessoa, false, motivo, em);
            Marcar(em);
            return Result.Sucesso();
        }

        // E3: o Publicador confirma a produção. Não muda o Estado (quem leva a prd a executando é o esteira-abrir) e não avança
        // o relógio do último evento, para não descartar webhook legítimo.
        public Result Confirmar(PessoaEntity pessoa, long abertaPorPessoaId, bool ehMor, string? motivo, DateTime em)
        {
            if (Etapa != EtapaDoFluxo.Prd || Estado != EstadoEtapa.AguardandoAprovacao || ConfirmadaEm is not null)
                return EstadoInvalido();

            var erro = ValidarDecisao(pessoa, abertaPorPessoaId, ehMor, motivo, out var autoaprovacao);
            if (erro is not null) return Result.Falha(erro);

            Registrar(pessoa, autoaprovacao, motivo, em);
            ConfirmadaEm = em;
            AtualizadaEm = em;
            return Result.Sucesso();
        }

        public const string CodigoFalhaDeDisparo = "acao-bot.falhou";

        // E4: o bot não conseguiu disparar a pipeline da Etapa (tag em outro SHA, sem trigger token, GitLab fora).
        // nao-iniciado ou falhou -> falhou com acao-bot.falhou (idempotente na reentrega). A ocupação do Ambiente é mantida por quem chama.
        public Result FalharNoDisparo(DateTime em, string codigo = CodigoFalhaDeDisparo)
        {
            // A prd, depois do Confirmar, segue em aguardando-aprovacao (com ConfirmadaEm) até o esteira-abrir: se o disparo falha aí,
            // ela também vai a falhou (senão o Fluxo fica preso e a ocupação nunca sai).
            var prdConfirmada = Etapa == EtapaDoFluxo.Prd && Estado == EstadoEtapa.AguardandoAprovacao && ConfirmadaEm is not null;
            if (Estado is not (EstadoEtapa.NaoIniciado or EstadoEtapa.Falhou) && !prdConfirmada)
                return TransicaoInvalida();

            Estado = EstadoEtapa.Falhou;
            CodigoFalha = codigo;
            Marcar(em);
            return Result.Sucesso();
        }

        // Falhou, ou barrada pelo gate antes do deploy: nos dois casos só uma pipeline nova tira a Etapa dali.
        public bool PodeSerReexecutada => Estado == EstadoEtapa.Falhou
            || (Estado == EstadoEtapa.Bloqueada && CodigoFalha is MotivosDoGate.Bloqueado or MotivosDoGate.AnaliseComErro);

        // E4: Reexecutar só vale com a Etapa falhou ou barrada no gate. Sobe a contagem e não muda o Estado (quem leva a executando é o esteira-abrir).
        public Result Reexecutar(DateTime em)
        {
            if (!PodeSerReexecutada)
                return Result.Falha(new Erro("etapa.reexecucao-invalida", "Só uma Etapa que falhou ou que o gate barrou pode ser reexecutada.", TipoErro.Conflict));

            TentativasDeDisparo++;
            AtualizadaEm = em;
            return Result.Sucesso();
        }

        // nao-iniciado -> aguardando-aprovacao, só na prd (chamado pelo Fluxo quando qa e hml estão decididos).
        internal Result AguardarAprovacao(DateTime em)
        {
            if (Etapa != EtapaDoFluxo.Prd || Estado != EstadoEtapa.NaoIniciado)
                return TransicaoInvalida();

            Estado = EstadoEtapa.AguardandoAprovacao;
            Marcar(em);
            return Result.Sucesso();
        }

        // Ordem: quem abriu (403), depois o motivo (422). Quem abriu e é MOR = autoaprovação.
        private static Erro? ValidarDecisao(
            PessoaEntity pessoa, long abertaPorPessoaId, bool ehMor, string? motivo, out bool autoaprovacao, long? quemPediuId = null)
        {
            autoaprovacao = pessoa.Id == abertaPorPessoaId;
            if (quemPediuId == pessoa.Id)
            {
                if (!ehMor)
                    return new Erro("hotfix.quem-pediu-nao-aprova", "Quem pediu o hotfix não aprova as etapas dele.", TipoErro.Forbidden);
                autoaprovacao = true;
            }

            if (autoaprovacao && !ehMor)
                return new Erro("aprovacao.quem-abriu-nao-decide", "Quem abriu a Entrega não decide as etapas dela.", TipoErro.Forbidden);

            if (motivo is not null ? !MotivoValido(motivo) : autoaprovacao)
                return CorpoInvalido();

            return null;
        }

        private void Registrar(PessoaEntity pessoa, bool autoaprovacao, string? motivo, DateTime em)
        {
            DecididaPorSub = pessoa.Sub;
            DecididaPorNome = pessoa.Nome;
            DecididaEm = em;
            MotivoDaDecisao = motivo;
            Autoaprovacao = autoaprovacao;
        }

        private static bool MotivoValido(string? motivo) => motivo is { Length: >= 10 and <= 2000 };

        private static Erro CorpoInvalido()
            => new("aprovacao.corpo-invalido", "O motivo deve ter de 10 a 2000 caracteres (obrigatório em reprovação e autoaprovação).", TipoErro.Validation);

        private static Result EstadoInvalido()
            => Result.Falha(new Erro("aprovacao.estado-invalido", "A Etapa não está no estado que a ação exige.", TipoErro.Conflict));

        // Webhook: status da pipeline guardada na Etapa. Só vale com a Etapa executando e com evento posterior ao último aplicado.
        public Result AplicarStatusDaPipeline(string? status, DateTime eventoEm)
        {
            if (eventoEm <= UltimoEventoEm)
                return Result.Falha(new Erro("etapa.evento-antigo", "O evento é mais antigo que o último aplicado à Etapa.", TipoErro.Conflict));

            (EstadoEtapa? Estado, string? Codigo) alvo = (Etapa, status) switch
            {
                (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml, "success") => (EstadoEtapa.AguardandoAprovacao, null),
                (EtapaDoFluxo.Prd, "success") => (EstadoEtapa.Concluido, null),
                (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml or EtapaDoFluxo.Prd, "failed") => (EstadoEtapa.Falhou, "pipeline.falhou"),
                (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml or EtapaDoFluxo.Prd, "canceled") => (EstadoEtapa.Falhou, "pipeline.cancelada"),
                _ => (null, null)
            };
            var (novo, codigo) = alvo;

            // created/pending/running/outros: sem mudança (e sem avançar o relógio do último evento).
            if (novo is null)
                return Estado == EstadoEtapa.Executando ? Result.Sucesso() : TransicaoInvalida();

            if (Estado != EstadoEtapa.Executando)
                return TransicaoInvalida();

            Estado = novo.Value;
            CodigoFalha = codigo;
            Marcar(eventoEm);
            return Result.Sucesso();
        }

        // E4: o Fluxo foi Superado; só avança AtualizadaEm (sempre muda o valor) para a gravação conferir o token da Etapa.
        internal void RegistrarSuperacao(DateTime em)
            => AtualizadaEm = em > AtualizadaEm ? em : AtualizadaEm.AddTicks(1);

        private void Marcar(DateTime em)
        {
            UltimoEventoEm = em;
            AtualizadaEm = em;
        }

        private static Result TransicaoInvalida()
            => Result.Falha(new Erro("etapa.transicao-invalida", "A transição não está prevista para o estado atual da Etapa.", TipoErro.Conflict));
    }
}
