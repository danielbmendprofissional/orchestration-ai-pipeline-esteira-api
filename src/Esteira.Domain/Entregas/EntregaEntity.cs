using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    public sealed record FatiaDaEntrega(string Codigo, bool ComFlag, bool ComContract = false);

    // Um Projeto tocado pela Entrega. QaHabilitado: o Ambiente qa do Projeto está habilitado no cadastro.
    public sealed record FluxoDaEntrega(ProjetoEntity Projeto, bool QaHabilitado, TipoMudanca TipoMudanca, IReadOnlyList<FatiaDaEntrega> Fatias);

    // Raiz do agregado: contém os Fluxos (um por Projeto) e as Fatias de cada Fluxo (ADR-0009, ADR-0022).
    public sealed class EntregaEntity : AggregateRoot
    {
        private const int NomeMaximo = 80;
        private readonly List<FluxoEntity> _fluxos = [];

        private EntregaEntity() { }

        public long AplicacaoId { get; private set; }
        public SituacaoEntrega Situacao { get; private set; }
        // E1a: nome dado na Abertura (1-80 caracteres, validado por quem abre); nulo nas Entregas antigas.
        public string? Nome { get; private set; }
        public long AbertaPorPessoaId { get; private set; }
        public DateTime AbertaEm { get; private set; }
        public IReadOnlyList<FluxoEntity> Fluxos => _fluxos;
        // E7: preenchidos uma vez (a Liberação é decidida uma vez por Entrega publicada).
        public DateTime? LiberacaoDecididaEm { get; private set; }
        public string? LiberacaoDecididaPorSub { get; private set; }
        // E3c: a Entrega de hotfix tem um Fluxo sem Fatias, aponta para o pedido e não tem Liberação.
        public TipoEntrega Tipo { get; private set; }
        public long? PedidoDeHotfixId { get; private set; }
        // E3c: gravada quando a Entrega encerra por Superada; é o que o índice único de Entrega viva por pedido enxerga.
        public DateTime? SuperadaEm { get; private set; }
        // E3c: não cancelada e não superada. A concluída continua ocupando o pedido.
        public bool OcupaPedidoDeHotfix => PedidoDeHotfixId is not null && Situacao != SituacaoEntrega.Cancelada && SuperadaEm is null;


        // Calculado das Etapas dos Fluxos, nunca gravado (E1b).
        public EstadoDaEntrega Estado => EstadoSemLiberacao();

        // Estado sem Features:E7. O hotfix não espera Liberação em nenhum caso.
        public EstadoDaEntrega EstadoSemLiberacao(IReadOnlyCollection<long>? fluxosEmRollback = null)
            => Tipo == TipoEntrega.Hotfix ? EstadoComLiberacao([], fluxosEmRollback) : EstadoDaEntrega.Calcular(_fluxos, fluxosEmRollback);

        // E7: estado com a Liberação (só com Features:E7). `selecionadas` são os estados das Fatias escolhidas na decisão.
        // E3c: no hotfix a decisão conta como tomada e sem Fatias: produção concluída é Concluida.
        public EstadoDaEntrega EstadoComLiberacao(IReadOnlyCollection<EstadoLiberacao> selecionadas, IReadOnlyCollection<long>? fluxosEmRollback = null)
            => EstadoDaEntrega.Calcular(_fluxos,
                new LiberacaoDaEntrega(Tipo == TipoEntrega.Hotfix ? AbertaEm : LiberacaoDecididaEm, selecionadas), fluxosEmRollback);

        // E7: confere sem gravar se a decisão da Liberação cabe agora: Entrega publicada (todos os Fluxos vivos com a prd concluida) e ainda não decidida.
        public Result PodeDecidirLiberacao()
        {
            if (LiberacaoDecididaEm is not null)
                return Result.Falha(new Erro("liberacao.ja-decidida", "A Liberação desta Entrega já foi decidida.", TipoErro.Conflict));
            if (EstadoComLiberacao([]).Estado != EstadoEntrega.PublicadaAguardandoLiberacao)
                return Result.Falha(new Erro("liberacao.entrega-nao-publicada", "A Entrega ainda não foi publicada em produção.", TipoErro.Conflict));

            return Result.Sucesso();
        }

        // E7: grava a decisão da Liberação. Só com a Entrega publicada (todos os Fluxos vivos com a prd concluida) e uma vez.
        public Result RegistrarDecisaoDeLiberacao(string sub, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            var pode = PodeDecidirLiberacao();
            if (!pode.IsSuccess)
                return pode;

            LiberacaoDecididaEm = em;
            LiberacaoDecididaPorSub = sub;
            return Result.Sucesso();
        }

        // E7: com a decisão tomada e nenhuma Fatia selecionada a esperar, a Entrega conclui e encerra. Devolve se encerrou agora.
        public bool EncerrarSeConcluida(IReadOnlyCollection<EstadoLiberacao> selecionadas)
        {
            if (Situacao != SituacaoEntrega.Aberta || EstadoComLiberacao(selecionadas).Estado != EstadoEntrega.Concluida)
                return false;

            Situacao = SituacaoEntrega.Encerrada;
            return true;
        }

        // E6: sem Fluxo vivo e com algum cancelado, a Entrega acaba cancelada (encerrada pelo humano). Devolve se encerrou agora.
        public bool EncerrarSeCancelada()
        {
            if (Situacao != SituacaoEntrega.Aberta || _fluxos.Any(f => f.Vivo) || !_fluxos.Any(f => f.Cancelado))
                return false;

            Situacao = SituacaoEntrega.Cancelada;
            return true;
        }

        // E6.2 (desvincular): os Fluxos dados passam para uma Entrega própria (mesma Aplicação, aberta por quem abriu a original), com Etapas,
        // ocupação e versão intactas. Guarda de onde saíram. A Entrega nova ainda precisa ser gravada por quem chama.
        public EntregaEntity Desvincular(IReadOnlyCollection<FluxoEntity> fluxos)
        {
            Guard.AgainstNull(fluxos, nameof(fluxos));

            var nova = new EntregaEntity { AplicacaoId = AplicacaoId, Situacao = SituacaoEntrega.Aberta, AbertaPorPessoaId = AbertaPorPessoaId, AbertaEm = AbertaEm };
            foreach (var fluxo in fluxos)
            {
                if (!_fluxos.Remove(fluxo))
                    throw new ArgumentException("O Fluxo não pertence a esta Entrega.", nameof(fluxos));

                fluxo.RegistrarOrigemDoDesvinculo(Id);
                nova._fluxos.Add(fluxo);
            }

            return nova;
        }

        // E4: todos os Fluxos Superados encerra a Entrega (as Fatias voltam a Prontas para Entrega). Devolve se encerrou agora.
        public bool EncerrarSeSuperada()
        {
            if (Situacao != SituacaoEntrega.Aberta || Estado.Estado != EstadoEntrega.Superada)
                return false;

            Situacao = SituacaoEntrega.Encerrada;
            SuperadaEm = _fluxos.Max(f => f.SuperadoEm);
            return true;
        }

        // E3c (ADR-0027): um Projeto (o do pedido), sem Fatias, versão PATCH. Nome = motivo cortado em 80.
        public static Result<EntregaEntity> AbrirHotfix(
            AplicacaoEntity aplicacao, PessoaEntity pessoa, ProjetoEntity projeto, bool qaHabilitado, PedidoDeHotfixEntity pedido, DateTime abertaEm)
        {
            Guard.AgainstNull(aplicacao, nameof(aplicacao));
            Guard.AgainstNull(pessoa, nameof(pessoa));
            Guard.AgainstNull(projeto, nameof(projeto));
            Guard.AgainstNull(pedido, nameof(pedido));

            if (pedido.AplicacaoId != aplicacao.Id || pedido.ProjetoId != projeto.Id)
                return new Erro("hotfix.projeto-invalido", "O Projeto não é o do pedido de hotfix.", TipoErro.Validation);
            if (!projeto.Ativo)
                return new Erro("entrega.projeto-invalido", "O Projeto não pertence à Aplicação ou está inativo.", TipoErro.Validation);
            if (!qaHabilitado)
                return new Erro("ambiente.desabilitado", "O Ambiente qa não está habilitado no Projeto.", TipoErro.Validation);

            var fluxo = FluxoEntity.Criar(projeto.Id, TipoMudanca.Patch, [], abertaEm);
            if (!fluxo.IsSuccess)
                return Result<EntregaEntity>.Falha([.. fluxo.Errors]);

            // Não corta um par substituto no meio.
            var corte = pedido.Motivo.Length <= NomeMaximo ? pedido.Motivo.Length
                : char.IsHighSurrogate(pedido.Motivo[NomeMaximo - 1]) ? NomeMaximo - 1 : NomeMaximo;
            var entrega = new EntregaEntity
            {
                AplicacaoId = aplicacao.Id,
                Situacao = SituacaoEntrega.Aberta,
                Tipo = TipoEntrega.Hotfix,
                PedidoDeHotfixId = pedido.Id,
                AbertaPorPessoaId = pessoa.Id,
                AbertaEm = abertaEm,
                Nome = pedido.Motivo[..corte]
            };
            entrega._fluxos.Add(fluxo.Value);
            return Result<EntregaEntity>.Sucesso(entrega);
        }

        public static Result<EntregaEntity> Abrir(AplicacaoEntity aplicacao, PessoaEntity pessoa, IReadOnlyList<FluxoDaEntrega> fluxos, DateTime abertaEm, string? nome = null)
        {
            Guard.AgainstNull(aplicacao, nameof(aplicacao));
            Guard.AgainstNull(pessoa, nameof(pessoa));
            Guard.AgainstNull(fluxos, nameof(fluxos));

            if (fluxos.Count == 0 || fluxos.Any(f => f.Fatias is null || f.Fatias.Count == 0))
                return new Erro("entrega.sem-fatias", "Selecione pelo menos uma Fatia para abrir a Entrega.", TipoErro.Validation);

            var entrega = new EntregaEntity
            {
                AplicacaoId = aplicacao.Id,
                Situacao = SituacaoEntrega.Aberta,
                AbertaPorPessoaId = pessoa.Id,
                AbertaEm = abertaEm,
                Nome = nome
            };
            var projetosVistos = new HashSet<Guid>();

            foreach (var item in fluxos)
            {
                Guard.AgainstNull(item.Projeto, nameof(item.Projeto));

                if (item.Projeto.AplicacaoId != aplicacao.Id || !item.Projeto.Ativo)
                    return new Erro("entrega.projeto-invalido", "O Projeto não pertence à Aplicação ou está inativo.", TipoErro.Validation);

                if (!item.QaHabilitado)
                    return new Erro("ambiente.desabilitado", "O Ambiente qa não está habilitado no Projeto.", TipoErro.Validation);

                if (!projetosVistos.Add(item.Projeto.PublicId))
                    return new Erro("entrega.fluxo-duplicado", "A Entrega só pode ter um Fluxo por Projeto.", TipoErro.Validation);

                if (item.TipoMudanca == TipoMudanca.Patch)
                    return new Erro("fluxo.tipo-invalido", "O tipo da mudança deve ser minor ou major.", TipoErro.Validation);

                var fluxo = FluxoEntity.Criar(item.Projeto.Id, item.TipoMudanca, item.Fatias, abertaEm);
                if (!fluxo.IsSuccess)
                    return Result<EntregaEntity>.Falha([.. fluxo.Errors]);

                entrega._fluxos.Add(fluxo.Value);
            }

            return Result<EntregaEntity>.Sucesso(entrega);
        }
    }
}
