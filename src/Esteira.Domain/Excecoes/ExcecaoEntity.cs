using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Excecoes
{
    // Persistidos como texto em kebab-case (falso-positivo, risco-aceito, pendente, ativa...). E2b.
    public enum TipoExcecao { FalsoPositivo, RiscoAceito }

    public enum EstadoExcecao { Pendente, Ativa, Reprovada, Revogada, Cancelada, Excluida }

    public enum OrigemExcecao { Pedido, Lote }

    public sealed record PessoaDaExcecao(string Sub, string Nome);

    // Entrada do pedido: o Achado é copiado no momento do pedido (o real é substituído em reenvio).
    public sealed record NovoPedidoDeExcecao(
        long AplicacaoId, string ChaveDoTipo, string AchadoTitulo, string AchadoFonte, string? AchadoRegraId, SeveridadeAchado AchadoSeveridade,
        TipoExcecao Tipo, IReadOnlyList<AmbienteDeploy> Ambientes, DateOnly ValidaAte, string Motivo,
        long? RenovaId, long? EntregaId, long? FluxoId);

    // Uma Exceção do lote: o Achado vem da última pipeline do Ambiente; `Ambiente` é o da Etapa; o motivo e `OrdenadaPor` são da ordem.
    public sealed record NovoLoteDeExcecao(
        long AplicacaoId, string ChaveDoTipo, string AchadoTitulo, string AchadoFonte, string? AchadoRegraId, SeveridadeAchado AchadoSeveridade,
        IReadOnlyList<AmbienteDeploy> Ambientes, DateOnly ValidaAte, string Motivo, string OrdenadaPor, long? EntregaId, long? FluxoId);

    // Exceção (E2b, spec 04-excecoes.md): cobre um tipo de Achado numa Aplicação, nos Ambientes marcados, até ValidaAte.
    // Vencida não é estado: deriva de ValidaAte na leitura. Texto de terceiro/pessoa nunca é interpretado nem logado.
    public sealed class ExcecaoEntity : EntityBase
    {
        public const int MaxChave = 300, MaxTitulo = 300, MaxFonte = 64, MaxRegraId = 200, MaxMotivo = 2000, MinMotivo = 20,
            MinMotivoDaDecisao = 10, MaxMotivoDaDecisao = 2000, MaxNome = 200, MaxSub = 200, MaxOrdenadaPor = 200,
            PrazoMaximoFalsoPositivo = 180, PrazoMaximoRiscoAceito = 90;

        private readonly List<AmbienteDeploy> _ambientes = [];

        private ExcecaoEntity() { }

        public long AplicacaoId { get; private set; }
        public string ChaveDoTipo { get; private set; } = string.Empty;
        public string AchadoTitulo { get; private set; } = string.Empty;
        public string AchadoFonte { get; private set; } = string.Empty;
        public string? AchadoRegraId { get; private set; }
        public SeveridadeAchado AchadoSeveridade { get; private set; }
        public TipoExcecao Tipo { get; private set; }
        public IReadOnlyList<AmbienteDeploy> Ambientes => _ambientes;
        public DateOnly ValidaAte { get; private set; }
        public string Motivo { get; private set; } = string.Empty;
        public EstadoExcecao Estado { get; private set; }
        public OrigemExcecao Origem { get; private set; }
        public string PedidaPorSub { get; private set; } = string.Empty;
        public string PedidaPorNome { get; private set; } = string.Empty;
        public DateTime PedidaEm { get; private set; }
        public string? DecididaPorSub { get; private set; }
        public string? DecididaPorNome { get; private set; }
        public DateTime? DecididaEm { get; private set; }
        public string? MotivoDaDecisao { get; private set; }
        public bool Autoaprovacao { get; private set; }
        public string? OrdenadaPor { get; private set; }
        public long? RenovaId { get; private set; }
        public long? EntregaId { get; private set; }
        public long? FluxoId { get; private set; }

        public static int PrazoMaximoEmDias(TipoExcecao tipo)
            => tipo == TipoExcecao.FalsoPositivo ? PrazoMaximoFalsoPositivo : PrazoMaximoRiscoAceito;

        public static Result<ExcecaoEntity> Pedir(NovoPedidoDeExcecao novo, PessoaDaExcecao pessoa, DateTime em)
        {
            Guard.AgainstNull(novo, nameof(novo));
            Guard.AgainstNull(pessoa, nameof(pessoa));
            Guard.AgainstNullOrWhiteSpace(pessoa.Sub, nameof(pessoa));

            // Mensagens sem o texto do Achado nem do motivo (texto de terceiro/pessoa nunca volta em erro).
            if (string.IsNullOrWhiteSpace(novo.ChaveDoTipo) || novo.ChaveDoTipo.Length > MaxChave)
                return Invalido("A chave do tipo de Achado deve ter de 1 a 300 caracteres.");
            if (string.IsNullOrWhiteSpace(novo.AchadoTitulo) || novo.AchadoTitulo.Length > MaxTitulo)
                return Invalido("O título do Achado deve ter de 1 a 300 caracteres.");
            if (string.IsNullOrWhiteSpace(novo.AchadoFonte) || novo.AchadoFonte.Length > MaxFonte)
                return Invalido("A fonte do Achado deve ter de 1 a 64 caracteres.");
            if (novo.AchadoRegraId is { Length: > MaxRegraId })
                return Invalido("O regra_id do Achado excede 200 caracteres.");
            if (!Enum.IsDefined(novo.AchadoSeveridade) || novo.AchadoSeveridade == SeveridadeAchado.Info)
                return Invalido("A severidade do Achado deve ser crítica, alta, média ou baixa.");
            if (!Enum.IsDefined(novo.Tipo))
                return Invalido("O tipo da Exceção deve ser falso-positivo ou risco-aceito.");
            if (novo.Ambientes is null || novo.Ambientes.Count is < 1 or > 3 || novo.Ambientes.Any(a => !Enum.IsDefined(a)) || novo.Ambientes.Distinct().Count() != novo.Ambientes.Count)
                return Invalido("Informe de 1 a 3 Ambientes distintos entre qa, hml e producao.");
            var hoje = DateOnly.FromDateTime(em);
            if (novo.ValidaAte <= hoje || novo.ValidaAte > hoje.AddDays(PrazoMaximoEmDias(novo.Tipo)))
                return Invalido($"A validade deve ser entre amanhã e {PrazoMaximoEmDias(novo.Tipo)} dias para este tipo.");
            if (string.IsNullOrWhiteSpace(novo.Motivo) || novo.Motivo.Length is < MinMotivo or > MaxMotivo)
                return Invalido("O motivo deve ter de 20 a 2000 caracteres.");

            var e = new ExcecaoEntity
            {
                AplicacaoId = novo.AplicacaoId,
                ChaveDoTipo = novo.ChaveDoTipo,
                AchadoTitulo = novo.AchadoTitulo,
                AchadoFonte = novo.AchadoFonte,
                AchadoRegraId = novo.AchadoRegraId,
                AchadoSeveridade = novo.AchadoSeveridade,
                Tipo = novo.Tipo,
                ValidaAte = novo.ValidaAte,
                Motivo = novo.Motivo,
                Estado = EstadoExcecao.Pendente,
                Origem = OrigemExcecao.Pedido,
                PedidaPorSub = pessoa.Sub,
                PedidaPorNome = pessoa.Nome ?? string.Empty,
                PedidaEm = em,
                RenovaId = novo.RenovaId,
                EntregaId = novo.EntregaId,
                FluxoId = novo.FluxoId
            };
            e._ambientes.AddRange(novo.Ambientes);
            return Result<ExcecaoEntity>.Sucesso(e);
        }

        // Forma da ordem do lote (antes de qualquer leitura): ordenadoPor 1–200, motivo 20–2000, validade entre amanhã e 90 dias.
        public static Result ValidarOrdemDeLote(string? ordenadoPor, string? motivo, DateOnly? validaAte, DateTime em)
        {
            if (string.IsNullOrWhiteSpace(ordenadoPor) || ordenadoPor.Length > MaxOrdenadaPor)
                return Result.Falha(new Erro("excecao.corpo-invalido", "Informe quem ordenou, com 1 a 200 caracteres.", TipoErro.Validation));
            if (string.IsNullOrWhiteSpace(motivo) || motivo.Length is < MinMotivo or > MaxMotivo)
                return Result.Falha(new Erro("excecao.corpo-invalido", "O motivo deve ter de 20 a 2000 caracteres.", TipoErro.Validation));
            var hoje = DateOnly.FromDateTime(em);
            if (validaAte is null || validaAte <= hoje || validaAte > hoje.AddDays(PrazoMaximoRiscoAceito))
                return Result.Falha(new Erro("excecao.corpo-invalido", $"A validade do lote deve ser entre amanhã e {PrazoMaximoRiscoAceito} dias.", TipoErro.Validation));
            return Result.Sucesso();
        }

        // Exceção do lote: já nasce `ativa` (risco-aceito, nos Ambientes da ordem), decidida por quem aceitou o lote. Não é autoaprovação.
        public static Result<ExcecaoEntity> DoLote(NovoLoteDeExcecao novo, PessoaDaExcecao pessoa, DateTime em)
        {
            Guard.AgainstNull(novo, nameof(novo));
            Guard.AgainstNull(pessoa, nameof(pessoa));

            var ordem = ValidarOrdemDeLote(novo.OrdenadaPor, novo.Motivo, novo.ValidaAte, em);
            if (!ordem.IsSuccess)
                return Result<ExcecaoEntity>.Falha(ordem.Errors.ToArray());

            var criada = Pedir(new NovoPedidoDeExcecao(
                novo.AplicacaoId, novo.ChaveDoTipo, novo.AchadoTitulo, novo.AchadoFonte, novo.AchadoRegraId, novo.AchadoSeveridade,
                TipoExcecao.RiscoAceito, novo.Ambientes, novo.ValidaAte, novo.Motivo, null, novo.EntregaId, novo.FluxoId), pessoa, em);
            if (!criada.IsSuccess)
                return criada;

            var e = criada.Value;
            e.Origem = OrigemExcecao.Lote;
            e.OrdenadaPor = novo.OrdenadaPor;
            e.Decidir(EstadoExcecao.Ativa, pessoa, null, em);
            return criada;
        }

        // pendente -> ativa. Quem pediu só aprova a própria sendo MOR, com motivo (autoaprovação).
        public Result Aprovar(PessoaDaExcecao pessoa, bool ehMor, string? motivo, DateTime em)
        {
            if (Estado != EstadoExcecao.Pendente)
                return Result.Falha(EstadoInvalido);

            var autoaprovacao = pessoa.Sub == PedidaPorSub;
            if (autoaprovacao && !ehMor)
                return Result.Falha(new Erro("excecao.autoaprovacao-nao-permitida", "Quem pediu a Exceção não pode aprová-la.", TipoErro.Forbidden));

            var informado = !string.IsNullOrWhiteSpace(motivo);
            if ((autoaprovacao || informado) && !MotivoDaDecisaoValido(motivo))
                return Result.Falha(MotivoCurto);

            Decidir(EstadoExcecao.Ativa, pessoa, informado ? motivo : null, em);
            Autoaprovacao = autoaprovacao;
            return Result.Sucesso();
        }

        // pendente -> reprovada.
        public Result Reprovar(PessoaDaExcecao pessoa, string motivo, DateTime em)
        {
            if (Estado != EstadoExcecao.Pendente)
                return Result.Falha(EstadoInvalido);
            if (!MotivoDaDecisaoValido(motivo))
                return Result.Falha(MotivoCurto);

            Decidir(EstadoExcecao.Reprovada, pessoa, motivo, em);
            return Result.Sucesso();
        }

        // ativa vigente -> revogada. Vencida não é revogada (já não cobre nada).
        public Result Revogar(PessoaDaExcecao pessoa, string motivo, DateTime em)
        {
            if (Estado != EstadoExcecao.Ativa || ValidaAte < DateOnly.FromDateTime(em))
                return Result.Falha(EstadoInvalido);
            if (!MotivoDaDecisaoValido(motivo))
                return Result.Falha(MotivoCurto);

            Decidir(EstadoExcecao.Revogada, pessoa, motivo, em);
            return Result.Sucesso();
        }

        // pendente -> cancelada, só por quem pediu.
        public Result Cancelar(PessoaDaExcecao pessoa, DateTime em)
        {
            if (Estado != EstadoExcecao.Pendente)
                return Result.Falha(EstadoInvalido);
            if (pessoa.Sub != PedidaPorSub)
                return Result.Falha(new Erro("excecao.sem-permissao", "Só quem pediu a Exceção pode cancelar o pedido.", TipoErro.Forbidden));

            Decidir(EstadoExcecao.Cancelada, pessoa, null, em);
            return Result.Sucesso();
        }

        // qualquer estado -> excluida: sai da lista e não cobre mais nada. A linha fica (Auditoria, RenovaId).
        public Result Excluir(PessoaDaExcecao pessoa, string motivo, DateTime em)
        {
            if (Estado == EstadoExcecao.Excluida)
                return Result.Falha(EstadoInvalido);
            if (!MotivoDaDecisaoValido(motivo))
                return Result.Falha(MotivoCurto);

            Decidir(EstadoExcecao.Excluida, pessoa, motivo, em);
            return Result.Sucesso();
        }

        // Pedido novo (pendente) ligado a esta; esta segue valendo até vencer ou ser revogada. Vale para ativa, vigente ou vencida.
        public Result<ExcecaoEntity> Renovar(PessoaDaExcecao pessoa, TipoExcecao tipo, IReadOnlyList<AmbienteDeploy> ambientes, DateOnly validaAte, string motivo, DateTime em)
        {
            if (Estado != EstadoExcecao.Ativa)
                return Result<ExcecaoEntity>.Falha(EstadoInvalido);

            return Pedir(new NovoPedidoDeExcecao(
                AplicacaoId, ChaveDoTipo, AchadoTitulo, AchadoFonte, AchadoRegraId, AchadoSeveridade,
                tipo, ambientes, validaAte, motivo, Id, EntregaId, FluxoId), pessoa, em);
        }

        // Ativa, dentro da validade (inclusive) e com o Ambiente marcado.
        public bool Vigente(DateOnly hoje, AmbienteDeploy ambiente)
            => Estado == EstadoExcecao.Ativa && ValidaAte >= hoje && _ambientes.Contains(ambiente);

        private void Decidir(EstadoExcecao novo, PessoaDaExcecao pessoa, string? motivo, DateTime em)
        {
            Estado = novo;
            DecididaPorSub = pessoa.Sub;
            DecididaPorNome = pessoa.Nome ?? string.Empty;
            DecididaEm = em;
            MotivoDaDecisao = motivo;
        }

        private static bool MotivoDaDecisaoValido(string? motivo)
            => !string.IsNullOrWhiteSpace(motivo) && motivo.Trim().Length >= MinMotivoDaDecisao && motivo.Length <= MaxMotivoDaDecisao;

        private static Result<ExcecaoEntity> Invalido(string mensagem)
            => Result<ExcecaoEntity>.Falha(new Erro("excecao.corpo-invalido", mensagem, TipoErro.Validation));

        private static Erro MotivoCurto { get; } = new("excecao.corpo-invalido", "O motivo da decisão deve ter de 10 a 2000 caracteres.", TipoErro.Validation);

        private static Erro EstadoInvalido { get; } = new("excecao.estado-invalido", "A transição não está prevista para o estado atual da Exceção.", TipoErro.Conflict);
    }
}
