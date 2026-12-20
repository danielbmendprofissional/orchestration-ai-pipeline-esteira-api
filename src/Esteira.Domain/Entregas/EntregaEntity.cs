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

        // Calculado das Etapas dos Fluxos, nunca gravado (E1b).
        public EstadoDaEntrega Estado => EstadoDaEntrega.Calcular(_fluxos);

        // E7: estado com a Liberação (só com Features:E7). `selecionadas` são os estados das Fatias escolhidas na decisão.
        public EstadoDaEntrega EstadoComLiberacao(IReadOnlyCollection<EstadoLiberacao> selecionadas, IReadOnlyCollection<long>? fluxosEmRollback = null)
            => EstadoDaEntrega.Calcular(_fluxos, new LiberacaoDaEntrega(LiberacaoDecididaEm, selecionadas), fluxosEmRollback);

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
            return true;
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

                var fluxo = FluxoEntity.Criar(item.Projeto.Id, item.TipoMudanca, item.Fatias, abertaEm);
                if (!fluxo.IsSuccess)
                    return Result<EntregaEntity>.Falha([.. fluxo.Errors]);

                entrega._fluxos.Add(fluxo.Value);
            }

            return Result<EntregaEntity>.Sucesso(entrega);
        }
    }
}
