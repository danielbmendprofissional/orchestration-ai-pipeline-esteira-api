using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Fatias
{
    // Persistidos como texto em kebab-case (abrir-review, aprovar, reprovar / pedida, executando...).
    // E4: DispararFluxo, Promover, Reexecutar e CancelarPipeline são Ações do Fluxo (sem Fatia nem MR); ComentarAtalho posta na MR da Fatia.
    public enum TipoAcaoBot { AbrirReview, Aprovar, Reprovar, Reabrir, DispararFluxo, Promover, Reexecutar, CancelarPipeline, ComentarAtalho, Rotular, Liberar, AplicarFlags, LerFlags, Reverter }

    public enum EstadoAcaoBot { Pedida, Executando, Confirmada, Falhou, Cancelada }

    // Ação do bot (ADR-0010; spec P2 "Dados"): a decisão do humano e o pedido da escrita no GitLab são a mesma linha.
    // pedida -> executando -> confirmada | falhou; pedida -> cancelada; nunca volta.
    public sealed class AcaoBotEntity : EntityBase
    {
        public const int ComentarioMaximo = 2000;

        private AcaoBotEntity() { }

        public long AplicacaoId { get; private set; }
        // Nulo no banco e em runtime nas Ações do Fluxo (E4). Declarado não-nulo para não propagar aviso aos consumidores de MR (Fatias); E4.2+ trata Ação de Fluxo antes de ler.
        public string FatiaCodigo { get; private set; } = default!;
        public long ProjetoId { get; private set; }
        public long MrIid { get; private set; }
        public TipoAcaoBot Tipo { get; private set; }
        public EstadoAcaoBot Estado { get; private set; }
        // <aplicação>:<fatia>:<tipo>:<projeto>:<mr>:<tentativa>; única no banco.
        public string ChaveIdempotencia { get; private set; } = default!;
        public long? DependeDeAcaoId { get; private set; }
        public long PedidaPorPessoaId { get; private set; }
        public string? Comentario { get; private set; }
        public DateTime PedidaEm { get; private set; }
        public DateTime AtualizadaEm { get; private set; }
        public string? CodigoErro { get; private set; }
        // P2b: pipeline criada pelo `abrir-review` (só Projeto Angular); é o que a consulta de status usa.
        public long? PipelineId { get; private set; }
        // P2b: a Ação falhada que esta repete (Reexecutar). Nula nas Ações normais.
        public long? ReexecucaoDeAcaoId { get; private set; }
        // E4: Ações do Fluxo guardam o Fluxo e o Ambiente alvo (nulos nas de MR). FatiaCodigo é nulo nelas e MrIid fica 0.
        public long? FluxoId { get; private set; }
        public AmbienteDeploy? Ambiente { get; private set; }
        // E6: o SHA alvo do Rollback na Ação `reverter` (o Motivo vai em Comentario). Nulo nas demais.
        public string? ShaAlvo { get; private set; }
        // E3c: nas ações da MR de um hotfix, o pedido entra no lugar do código da Fatia (FatiaCodigo nulo, FluxoId nulo).
        public long? PedidoDeHotfixId { get; private set; }

        // As Ações que a gaveta de review da Fatia mostra; as de Fluxo (e o `comentar-atalho`) ficam fora.
        public static bool EhDeReview(TipoAcaoBot tipo)
            => tipo is TipoAcaoBot.AbrirReview or TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir;

        private static bool EhDeFluxo(TipoAcaoBot tipo)
            => tipo is TipoAcaoBot.DispararFluxo or TipoAcaoBot.Promover or TipoAcaoBot.Reexecutar or TipoAcaoBot.CancelarPipeline or TipoAcaoBot.Rotular
                or TipoAcaoBot.Liberar or TipoAcaoBot.AplicarFlags or TipoAcaoBot.LerFlags or TipoAcaoBot.Reverter;

        // <aplicação>:<fluxo>:<tipo>:<ambiente>:<tentativa>[:p<pipeline>] (o cancelamento da pipeline órfã leva a pipeline para não colidir com outro cancelar-pipeline do ambiente).
        public static string MontarChaveDeFluxo(long aplicacaoId, long fluxoId, TipoAcaoBot tipo, AmbienteDeploy ambiente, int tentativa, long? pipelineId = null)
            => $"{aplicacaoId}:{fluxoId}:{NomeDoTipo(tipo)}:{NomeDoAmbiente(ambiente)}:{tentativa}{(pipelineId is null ? string.Empty : $":p{pipelineId}")}";

        // Ação do Fluxo (E4): outbox da orquestração, sem Fatia nem MR. Tipo de MR aqui é erro de programação.
        public static Result<AcaoBotEntity> CriarDeFluxo(
            long aplicacaoId, long projetoId, long fluxoId, TipoAcaoBot tipo, AmbienteDeploy ambiente, int tentativa,
            long pedidaPorPessoaId, DateTime pedidaEm, string? comentario = null, long? pipelineNaChave = null, long? dependeDeAcaoId = null, string? shaAlvo = null)
        {
            Guard.AgainstInvalidEnum<TipoAcaoBot>(tipo, nameof(tipo));
            Guard.AgainstInvalidEnum<AmbienteDeploy>(ambiente, nameof(ambiente));
            if (!EhDeFluxo(tipo))
                throw new ArgumentException("O tipo não é de uma Ação do Fluxo.", nameof(tipo));

            return Result<AcaoBotEntity>.Sucesso(new AcaoBotEntity
            {
                AplicacaoId = aplicacaoId,
                ProjetoId = projetoId,
                FluxoId = fluxoId,
                Ambiente = ambiente,
                MrIid = 0,
                DependeDeAcaoId = dependeDeAcaoId,
                Tipo = tipo,
                Estado = EstadoAcaoBot.Pedida,
                ChaveIdempotencia = MontarChaveDeFluxo(aplicacaoId, fluxoId, tipo, ambiente, tentativa, pipelineNaChave),
                PedidaPorPessoaId = pedidaPorPessoaId,
                Comentario = comentario,
                ShaAlvo = shaAlvo,
                PedidaEm = pedidaEm,
                AtualizadaEm = pedidaEm
            });
        }

        // E4.8: no `reexecutar`, o Comentario guarda a escolha da imagem (o executor não decide sozinho: depende de quem pediu e da chave do qa).
        public const string ReaproveitarImagem = "reaproveitar-imagem";
        public const string ReconstruirImagem = "reconstruir-imagem";

        public static string MontarChave(long aplicacaoId, string fatiaCodigo, TipoAcaoBot tipo, long projetoId, long mrIid, int tentativa)
            => $"{aplicacaoId}:{fatiaCodigo}:{NomeDoTipo(tipo)}:{projetoId}:{mrIid}:{tentativa}";

        public static Result<AcaoBotEntity> Criar(
            long aplicacaoId, string fatiaCodigo, long projetoId, long mrIid, TipoAcaoBot tipo, int tentativa,
            long? dependeDeAcaoId, long pedidaPorPessoaId, string? comentario, DateTime pedidaEm,
            long? reexecucaoDeAcaoId = null)
        {
            Guard.AgainstNullOrWhiteSpace(fatiaCodigo, nameof(fatiaCodigo));
            Guard.AgainstInvalidEnum<TipoAcaoBot>(tipo, nameof(tipo));
            if (EhDeFluxo(tipo))
                throw new ArgumentException("Ação do Fluxo se cria por CriarDeFluxo.", nameof(tipo));

            if (ComentarioInvalido(tipo, comentario))
                return ErroDeComentario;

            return Result<AcaoBotEntity>.Sucesso(new AcaoBotEntity
            {
                AplicacaoId = aplicacaoId,
                FatiaCodigo = fatiaCodigo,
                ProjetoId = projetoId,
                MrIid = mrIid,
                Tipo = tipo,
                Estado = EstadoAcaoBot.Pedida,
                ChaveIdempotencia = MontarChave(aplicacaoId, fatiaCodigo, tipo, projetoId, mrIid, tentativa),
                DependeDeAcaoId = dependeDeAcaoId,
                PedidaPorPessoaId = pedidaPorPessoaId,
                Comentario = comentario,
                PedidaEm = pedidaEm,
                AtualizadaEm = pedidaEm,
                ReexecucaoDeAcaoId = reexecucaoDeAcaoId
            });
        }

        // <aplicação>:hotfix-<pedido>:<tipo>:<projeto>:<mr>:<tentativa>.
        public static string MontarChaveDeHotfix(long aplicacaoId, long pedidoDeHotfixId, TipoAcaoBot tipo, long projetoId, long mrIid, int tentativa)
            => $"{aplicacaoId}:hotfix-{pedidoDeHotfixId}:{NomeDoTipo(tipo)}:{projetoId}:{mrIid}:{tentativa}";

        // E3c: aprovar, reprovar e reabrir a MR `hotfix/*`. Outro tipo é erro de programação.
        public static Result<AcaoBotEntity> CriarDeHotfix(
            long aplicacaoId, long pedidoDeHotfixId, long projetoId, long mrIid, TipoAcaoBot tipo, int tentativa,
            long pedidaPorPessoaId, string? comentario, DateTime pedidaEm, long? reexecucaoDeAcaoId = null)
        {
            if (tipo is not (TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar or TipoAcaoBot.Reabrir))
                throw new ArgumentException("O tipo não é de uma Ação da MR de hotfix.", nameof(tipo));
            if (pedidoDeHotfixId <= 0)
                throw new ArgumentOutOfRangeException(nameof(pedidoDeHotfixId), "O pedido precisa estar gravado.");
            if (ComentarioInvalido(tipo, comentario))
                return ErroDeComentario;

            return Result<AcaoBotEntity>.Sucesso(new AcaoBotEntity
            {
                AplicacaoId = aplicacaoId,
                PedidoDeHotfixId = pedidoDeHotfixId,
                ProjetoId = projetoId,
                MrIid = mrIid,
                Tipo = tipo,
                Estado = EstadoAcaoBot.Pedida,
                ChaveIdempotencia = MontarChaveDeHotfix(aplicacaoId, pedidoDeHotfixId, tipo, projetoId, mrIid, tentativa),
                PedidaPorPessoaId = pedidaPorPessoaId,
                Comentario = comentario,
                PedidaEm = pedidaEm,
                AtualizadaEm = pedidaEm,
                ReexecucaoDeAcaoId = reexecucaoDeAcaoId
            });
        }

        private static bool ComentarioInvalido(TipoAcaoBot tipo, string? comentario)
            => tipo is TipoAcaoBot.Reprovar or TipoAcaoBot.ComentarAtalho
                ? string.IsNullOrWhiteSpace(comentario) || comentario.Length > ComentarioMaximo
                : comentario is not null;

        private static Erro ErroDeComentario => new("fatia.comentario-invalido",
            "O comentário é obrigatório (1 a 2000 caracteres) ao reprovar e não existe nas outras ações.", TipoErro.Validation);

        // Grava a pipeline que o GitLab criou para o `abrir-review`. Id inválido é erro de programação.
        public void RegistrarPipeline(long pipelineId)
        {
            if (pipelineId <= 0)
                throw new ArgumentOutOfRangeException(nameof(pipelineId), "O id da pipeline precisa ser positivo.");

            PipelineId = pipelineId;
        }

        public Result Iniciar(DateTime quando) => Transitar(EstadoAcaoBot.Pedida, EstadoAcaoBot.Executando, quando, null);

        // A marca de resultado não registrado atravessa a confirmação: a pipeline fez o que tinha de fazer, só não avisou a Esteira.
        public const string ResultadoNaoRegistrado = "pipeline.resultado-nao-registrado";

        public Result Confirmar(DateTime quando)
            => Transitar(EstadoAcaoBot.Executando, EstadoAcaoBot.Confirmada, quando, CodigoErro == ResultadoNaoRegistrado ? CodigoErro : null);

        public void MarcarResultadoNaoRegistrado() => CodigoErro = ResultadoNaoRegistrado;

        public void ConfirmarRegistro(DateTime quando)
        {
            if (CodigoErro != ResultadoNaoRegistrado)
                return;

            CodigoErro = null;
            AtualizadaEm = quando;
        }

        public Result Falhar(string? codigoErro, DateTime quando) => Transitar(EstadoAcaoBot.Executando, EstadoAcaoBot.Falhou, quando, codigoErro);

        // E4 review: a pipeline da Reexecução terminou ruim antes de chegar à Etapa; a Ação deixa de contar como "em curso".
        public Result SoltarReexecucao(string codigoErro, DateTime quando)
            => Tipo == TipoAcaoBot.Reexecutar
                ? Transitar(EstadoAcaoBot.Confirmada, EstadoAcaoBot.Falhou, quando, codigoErro)
                : Result.Falha(new Erro("acao-bot.transicao-invalida", $"A ação {Tipo} não é uma reexecução.", TipoErro.Conflict));

        // O preview foi apagado a pedido: o `abrir-review` confirmado deixa de valer e a Fatia pode pedir outro.
        public const string CodigoPreviewApagado = "preview.apagado";

        public Result SoltarPreview(DateTime quando)
            => Tipo == TipoAcaoBot.AbrirReview
                ? Transitar(EstadoAcaoBot.Confirmada, EstadoAcaoBot.Cancelada, quando, CodigoPreviewApagado)
                : Result.Falha(new Erro("acao-bot.transicao-invalida", $"A ação {Tipo} não é de preview.", TipoErro.Conflict));

        public Result Cancelar(DateTime quando) => Transitar(EstadoAcaoBot.Pedida, EstadoAcaoBot.Cancelada, quando, null);

        // API primeiro (ADR-0025): a Ação que depende de outra (a do front) só passa a executando com a dependência confirmada.
        // Sem DependeDeAcaoId, inicia como Iniciar.
        public Result IniciarAposDependencia(AcaoBotEntity? dependencia, DateTime quando)
        {
            if (DependeDeAcaoId is not null && (dependencia is null || dependencia.Id != DependeDeAcaoId || dependencia.Estado != EstadoAcaoBot.Confirmada))
                return Result.Falha(new Erro("acao-bot.dependencia-nao-confirmada",
                    "A ação depende de outra que ainda não foi confirmada.", TipoErro.Conflict));

            return Iniciar(quando);
        }

        // Se a dependência (a Ação da API) falhou, esta Ação (a do front) é cancelada.
        public Result CancelarSeDependenciaFalhou(AcaoBotEntity? dependencia, DateTime quando)
        {
            if (DependeDeAcaoId is null || dependencia is null || dependencia.Id != DependeDeAcaoId || dependencia.Estado != EstadoAcaoBot.Falhou)
                return Result.Falha(new Erro("acao-bot.dependencia-nao-falhou",
                    "A ação só é cancelada quando a ação de que depende falhou.", TipoErro.Conflict));

            return Cancelar(quando);
        }

        private Result Transitar(EstadoAcaoBot de, EstadoAcaoBot para, DateTime quando, string? codigoErro)
        {
            if (Estado != de)
                return Result.Falha(new Erro("acao-bot.transicao-invalida",
                    $"A ação não pode ir de {Estado} para {para}.", TipoErro.Conflict));

            Estado = para;
            AtualizadaEm = quando;
            CodigoErro = codigoErro;
            return Result.Sucesso();
        }

        private static string NomeDoTipo(TipoAcaoBot tipo) => tipo switch
        {
            TipoAcaoBot.AbrirReview => "abrir-review",
            TipoAcaoBot.Aprovar => "aprovar",
            TipoAcaoBot.Reprovar => "reprovar",
            TipoAcaoBot.Reabrir => "reabrir",
            TipoAcaoBot.DispararFluxo => "disparar-fluxo",
            TipoAcaoBot.Promover => "promover",
            TipoAcaoBot.Reexecutar => "reexecutar",
            TipoAcaoBot.CancelarPipeline => "cancelar-pipeline",
            TipoAcaoBot.ComentarAtalho => "comentar-atalho",
            TipoAcaoBot.Rotular => "rotular",
            TipoAcaoBot.Liberar => "liberar",
            TipoAcaoBot.AplicarFlags => "aplicar-flags",
            TipoAcaoBot.LerFlags => "ler-flags",
            TipoAcaoBot.Reverter => "reverter",
            _ => throw new ArgumentOutOfRangeException(nameof(tipo))
        };

        private static string NomeDoAmbiente(AmbienteDeploy ambiente) => ambiente switch
        {
            AmbienteDeploy.Qa => "qa",
            AmbienteDeploy.Hml => "hml",
            AmbienteDeploy.Producao => "producao",
            _ => throw new ArgumentOutOfRangeException(nameof(ambiente))
        };
    }
}
