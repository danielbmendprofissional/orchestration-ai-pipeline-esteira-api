using Esteira.Application.Common.Extensions;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Excecoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Common.Persistence.Extensions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Excecoes
{
    // Leitura das Exceções (EsteiraReadContext, sem tracking). Vencida e vencendo são derivadas de ValidaAte e do dia de hoje (UTC), nunca gravadas.
    // Texto de pessoa e de terceiro sai como foi gravado; nada aqui escreve em log.
    public sealed class ExcecaoQuery(EsteiraReadContext contexto) : IExcecaoQuery
    {
        private const int MaxOcorrencias = 20;
        private const int MaxLidos = 500;

        // Projeção plana (member-init, para o `sort` do PaginarAsync); o mapeamento para o DTO é na memória.
        public sealed class Linha
        {
            public long Id { get; init; }
            public Guid PublicId { get; init; }
            public Guid AplicacaoPublicId { get; init; }
            public string AplicacaoNome { get; init; } = string.Empty;
            public string ChaveDoTipo { get; init; } = string.Empty;
            public string AchadoTitulo { get; init; } = string.Empty;
            public string AchadoFonte { get; init; } = string.Empty;
            public string? AchadoRegraId { get; init; }
            public SeveridadeAchado AchadoSeveridade { get; init; }
            public TipoExcecao Tipo { get; init; }
            public List<AmbienteDeploy> Ambientes { get; init; } = [];
            public DateOnly ValidaAte { get; init; }
            public string Motivo { get; init; } = string.Empty;
            public EstadoExcecao Estado { get; init; }
            public OrigemExcecao Origem { get; init; }
            public string PedidaPorNome { get; init; } = string.Empty;
            public DateTime PedidaEm { get; init; }
            public string? DecididaPorNome { get; init; }
            public DateTime? DecididaEm { get; init; }
            public string? MotivoDaDecisao { get; init; }
            public bool Autoaprovacao { get; init; }
            // Para o `sort` por severidade: o texto gravado do enum não ordena por gravidade.
            public int Gravidade { get; init; }
            public string? OrdenadaPor { get; init; }
            public Guid? RenovaPublicId { get; init; }
            public Guid? EntregaPublicId { get; init; }
            public Guid? FluxoPublicId { get; init; }
        }

        private static readonly OrdenacaoPadrao<Linha> Padrao = OrdenacaoPadrao<Linha>.Por(l => l.PedidaEm, true).Depois(l => l.Id, true);

        private IQueryable<Linha> Linhas(IQueryable<ExcecaoEntity> origem)
        {
            var aplicacoes = contexto.Set<AplicacaoEntity>();
            var excecoes = contexto.Set<ExcecaoEntity>();
            var entregas = contexto.Set<EntregaEntity>();
            var fluxos = contexto.Set<FluxoEntity>();
            return origem.Select(e => new Linha
            {
                Id = e.Id,
                PublicId = e.PublicId,
                AplicacaoPublicId = aplicacoes.Where(a => a.Id == e.AplicacaoId).Select(a => a.PublicId).First(),
                AplicacaoNome = aplicacoes.Where(a => a.Id == e.AplicacaoId).Select(a => a.Nome).First(),
                ChaveDoTipo = e.ChaveDoTipo,
                AchadoTitulo = e.AchadoTitulo,
                AchadoFonte = e.AchadoFonte,
                AchadoRegraId = e.AchadoRegraId,
                AchadoSeveridade = e.AchadoSeveridade,
                Gravidade = e.AchadoSeveridade == SeveridadeAchado.Critica ? 4
                    : e.AchadoSeveridade == SeveridadeAchado.Alta ? 3
                    : e.AchadoSeveridade == SeveridadeAchado.Media ? 2
                    : e.AchadoSeveridade == SeveridadeAchado.Baixa ? 1 : 0,
                Tipo = e.Tipo,
                Ambientes = EF.Property<List<AmbienteDeploy>>(e, "_ambientes"),
                ValidaAte = e.ValidaAte,
                Motivo = e.Motivo,
                Estado = e.Estado,
                Origem = e.Origem,
                PedidaPorNome = e.PedidaPorNome,
                PedidaEm = e.PedidaEm,
                DecididaPorNome = e.DecididaPorNome,
                DecididaEm = e.DecididaEm,
                MotivoDaDecisao = e.MotivoDaDecisao,
                Autoaprovacao = e.Autoaprovacao,
                OrdenadaPor = e.OrdenadaPor,
                RenovaPublicId = e.RenovaId == null ? null : excecoes.Where(x => x.Id == e.RenovaId).Select(x => (Guid?)x.PublicId).FirstOrDefault(),
                EntregaPublicId = e.EntregaId == null ? null : entregas.Where(x => x.Id == e.EntregaId).Select(x => (Guid?)x.PublicId).FirstOrDefault(),
                FluxoPublicId = e.FluxoId == null ? null : fluxos.Where(x => x.Id == e.FluxoId).Select(x => (Guid?)x.PublicId).FirstOrDefault()
            });
        }

        private static ExcecaoDto Mapear(Linha l, DateOnly hoje) => new()
        {
            Id = l.PublicId,
            AplicacaoId = l.AplicacaoPublicId,
            AplicacaoNome = l.AplicacaoNome,
            ChaveDoTipo = l.ChaveDoTipo,
            AchadoTitulo = l.AchadoTitulo,
            AchadoFonte = l.AchadoFonte,
            AchadoRegraId = l.AchadoRegraId,
            AchadoSeveridade = EnumKebab.Texto(l.AchadoSeveridade),
            Tipo = EnumKebab.Texto(l.Tipo),
            Ambientes = l.Ambientes.Select(a => EnumKebab.Texto(a)).ToList(),
            ValidaAte = l.ValidaAte,
            Motivo = l.Motivo,
            Estado = EnumKebab.Texto(l.Estado),
            Vencida = l.Estado == EstadoExcecao.Ativa && l.ValidaAte < hoje,
            Vencendo = l.Estado == EstadoExcecao.Ativa && l.ValidaAte >= hoje && l.ValidaAte <= hoje.AddDays(GruposDeExcecao.DiasParaVencer),
            Origem = EnumKebab.Texto(l.Origem),
            PedidaPorNome = l.PedidaPorNome,
            PedidaEm = l.PedidaEm,
            DecididaPorNome = l.DecididaPorNome,
            DecididaEm = l.DecididaEm,
            MotivoDaDecisao = l.MotivoDaDecisao,
            Autoaprovacao = l.Autoaprovacao,
            OrdenadaPor = l.OrdenadaPor,
            RenovaId = l.RenovaPublicId,
            EntregaId = l.EntregaPublicId,
            FluxoId = l.FluxoPublicId
        };

        // Só as Exceções das Aplicações em que a pessoa tem papel (MOR: todas), com o filtro de Aplicação e a busca (curinga escapado).
        private IQueryable<ExcecaoEntity> Escopo(FiltroDeExcecoes filtro, string sub, bool ehMor)
        {
            var papeis = contexto.Set<PapelAplicacaoEntity>();
            var aplicacoes = contexto.Set<AplicacaoEntity>();
            var consulta = contexto.Set<ExcecaoEntity>()
                .Where(e => e.Estado != EstadoExcecao.Excluida && (ehMor || papeis.Any(p => p.AplicacaoId == e.AplicacaoId && p.Usuario == sub)));

            if (filtro.AplicacaoId is { } aplicacaoId)
                consulta = consulta.Where(e => aplicacoes.Any(a => a.Id == e.AplicacaoId && a.PublicId == aplicacaoId));

            if (!string.IsNullOrWhiteSpace(filtro.Busca))
            {
                var padrao = $"%{filtro.Busca.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                consulta = consulta.Where(e =>
                    EF.Functions.ILike(e.AchadoTitulo, padrao, "\\")
                    || EF.Functions.ILike(e.ChaveDoTipo, padrao, "\\")
                    || (e.AchadoRegraId != null && EF.Functions.ILike(e.AchadoRegraId, padrao, "\\")));
            }

            return consulta;
        }

        private static IQueryable<ExcecaoEntity> DoGrupo(IQueryable<ExcecaoEntity> consulta, string grupo, DateOnly hoje)
        {
            var limite = hoje.AddDays(GruposDeExcecao.DiasParaVencer);
            return grupo switch
            {
                GruposDeExcecao.Pendentes => consulta.Where(e => e.Estado == EstadoExcecao.Pendente),
                GruposDeExcecao.Ativas => consulta.Where(e => e.Estado == EstadoExcecao.Ativa && e.ValidaAte >= hoje),
                GruposDeExcecao.Vencendo => consulta.Where(e => e.Estado == EstadoExcecao.Ativa && e.ValidaAte >= hoje && e.ValidaAte <= limite),
                GruposDeExcecao.Vencidas => consulta.Where(e => e.Estado == EstadoExcecao.Ativa && e.ValidaAte < hoje),
                GruposDeExcecao.Encerradas => consulta.Where(e => e.Estado == EstadoExcecao.Reprovada || e.Estado == EstadoExcecao.Revogada || e.Estado == EstadoExcecao.Cancelada),
                _ => consulta
            };
        }

        public async Task<Result<PaginaDto<ExcecaoDto>>> ListarAsync(
            PaginacaoDto paginacao, FiltroDeExcecoes filtro, string sub, bool ehMor, DateOnly hoje, CancellationToken cancellationToken = default)
        {
            var consulta = DoGrupo(Escopo(filtro, sub, ehMor), filtro.Grupo, hoje);
            var pagina = await Linhas(consulta).PaginarAsync(paginacao, l => l, Padrao, cancellationToken);
            if (!pagina.IsSuccess)
                return Result<PaginaDto<ExcecaoDto>>.Falha(pagina.Errors.ToArray());

            return Result<PaginaDto<ExcecaoDto>>.Sucesso(new PaginaDto<ExcecaoDto>
            {
                Itens = pagina.Value.Itens.Select(l => Mapear(l, hoje)).ToList(),
                Pagina = pagina.Value.Pagina,
                TamanhoPagina = pagina.Value.TamanhoPagina,
                Total = pagina.Value.Total
            });
        }

        public async Task<ContagensDeExcecaoDto> ContarAsync(FiltroDeExcecoes filtro, string sub, bool ehMor, DateOnly hoje, CancellationToken cancellationToken = default)
        {
            var escopo = Escopo(filtro, sub, ehMor);
            return new ContagensDeExcecaoDto(
                await DoGrupo(escopo, GruposDeExcecao.Pendentes, hoje).CountAsync(cancellationToken),
                await DoGrupo(escopo, GruposDeExcecao.Ativas, hoje).CountAsync(cancellationToken),
                await DoGrupo(escopo, GruposDeExcecao.Vencendo, hoje).CountAsync(cancellationToken),
                await DoGrupo(escopo, GruposDeExcecao.Vencidas, hoje).CountAsync(cancellationToken),
                await DoGrupo(escopo, GruposDeExcecao.Encerradas, hoje).CountAsync(cancellationToken),
                await escopo.CountAsync(cancellationToken));
        }

        public async Task<ExcecaoDetalheDto?> ObterAsync(Guid publicId, DateOnly hoje, CancellationToken cancellationToken = default)
        {
            var linha = await Linhas(contexto.Set<ExcecaoEntity>().Where(e => e.PublicId == publicId)).FirstOrDefaultAsync(cancellationToken);
            if (linha is null)
                return null;

            var basico = Mapear(linha, hoje);
            var aplicacaoId = await contexto.Set<ExcecaoEntity>().Where(e => e.Id == linha.Id).Select(e => e.AplicacaoId).FirstAsync(cancellationToken);

            // Onde o Achado de mesma ChaveDoTipo aparece na Aplicação: Entrega, Fluxo e Etapa, a mais recente primeiro.
            var ocorrencias = await (
                from a in contexto.Set<AchadoEntity>()
                join an in contexto.Set<AnaliseEntity>() on a.AnaliseId equals an.Id
                join f in contexto.Set<FluxoEntity>() on an.FluxoId equals f.Id
                join en in contexto.Set<EntregaEntity>() on f.EntregaId equals en.Id
                where en.AplicacaoId == aplicacaoId && a.ChaveDoTipo == linha.ChaveDoTipo
                group an by new { Entrega = en.PublicId, Fluxo = f.PublicId, an.Ambiente } into g
                select new { g.Key.Entrega, g.Key.Fluxo, g.Key.Ambiente, Recebida = g.Max(x => x.RecebidaEm) })
                .OrderByDescending(x => x.Recebida).ThenBy(x => x.Fluxo)
                .Take(MaxOcorrencias)
                .ToListAsync(cancellationToken);

            var locais = await LocaisAsync(aplicacaoId, linha.ChaveDoTipo, cancellationToken);

            return new ExcecaoDetalheDto
            {
                Locais = locais,
                Id = basico.Id, AplicacaoId = basico.AplicacaoId, AplicacaoNome = basico.AplicacaoNome, ChaveDoTipo = basico.ChaveDoTipo,
                AchadoTitulo = basico.AchadoTitulo, AchadoFonte = basico.AchadoFonte, AchadoRegraId = basico.AchadoRegraId,
                AchadoSeveridade = basico.AchadoSeveridade, Tipo = basico.Tipo, Ambientes = basico.Ambientes, ValidaAte = basico.ValidaAte,
                Motivo = basico.Motivo, Estado = basico.Estado, Vencida = basico.Vencida, Vencendo = basico.Vencendo, Origem = basico.Origem,
                PedidaPorNome = basico.PedidaPorNome, PedidaEm = basico.PedidaEm, DecididaPorNome = basico.DecididaPorNome,
                DecididaEm = basico.DecididaEm, MotivoDaDecisao = basico.MotivoDaDecisao, Autoaprovacao = basico.Autoaprovacao,
                OrdenadaPor = basico.OrdenadaPor, RenovaId = basico.RenovaId, EntregaId = basico.EntregaId, FluxoId = basico.FluxoId,
                OndeAparece = ocorrencias.Select(o => new OcorrenciaDoAchadoDto
                {
                    EntregaId = o.Entrega,
                    FluxoId = o.Fluxo,
                    Etapa = o.Ambiente switch { AmbienteDeploy.Qa => "qa", AmbienteDeploy.Hml => "hml", _ => "prd" },
                    RecebidaEm = o.Recebida
                }).ToList()
            };
        }

        // Arquivo, linha e trecho na última Entrega da Aplicação em que o tipo apareceu (o mais recente vale em caso de repetição).
        private async Task<List<LocalDoAchadoDto>> LocaisAsync(long aplicacaoId, string chaveDoTipo, CancellationToken cancellationToken)
        {
            var doTipo =
                from a in contexto.Set<AchadoEntity>()
                join an in contexto.Set<AnaliseEntity>() on a.AnaliseId equals an.Id
                join f in contexto.Set<FluxoEntity>() on an.FluxoId equals f.Id
                join en in contexto.Set<EntregaEntity>() on f.EntregaId equals en.Id
                where en.AplicacaoId == aplicacaoId && a.ChaveDoTipo == chaveDoTipo && a.Arquivo != null
                select new { a.Id, a.Arquivo, a.Linha, a.Trecho, a.Descricao, an.RecebidaEm, EntregaId = en.Id, f.ProjetoId };

            var ultima = await doTipo.OrderByDescending(x => x.RecebidaEm).ThenByDescending(x => x.Id)
                .Select(x => (long?)x.EntregaId).FirstOrDefaultAsync(cancellationToken);
            if (ultima is null)
                return [];

            var projetos = contexto.Set<ProjetoEntity>();
            var lidos = await doTipo.Where(x => x.EntregaId == ultima)
                .OrderByDescending(x => x.RecebidaEm).ThenBy(x => x.Id)
                .Take(MaxLidos)
                .Select(x => new { x.Arquivo, x.Linha, x.Trecho, x.Descricao, Projeto = projetos.Where(p => p.Id == x.ProjetoId).Select(p => p.Nome).First() })
                .ToListAsync(cancellationToken);

            return lidos.DistinctBy(x => (x.Projeto, x.Arquivo, x.Linha, x.Descricao))
                .OrderBy(x => x.Projeto).ThenBy(x => x.Arquivo).ThenBy(x => x.Linha)
                .Take(MaxOcorrencias)
                .Select(x => new LocalDoAchadoDto { Projeto = x.Projeto, Arquivo = x.Arquivo!, Linha = x.Linha, Trecho = x.Trecho, Descricao = x.Descricao })
                .ToList();
        }

        public Task<long?> AplicacaoDaExcecaoAsync(Guid publicId, CancellationToken cancellationToken = default)
            => contexto.Set<ExcecaoEntity>().Where(e => e.PublicId == publicId).Select(e => (long?)e.AplicacaoId).FirstOrDefaultAsync(cancellationToken);

        public async Task<AchadoConhecido?> ObterAchadoConhecidoAsync(long aplicacaoId, string chaveDoTipo, CancellationToken cancellationToken = default)
        {
            var achado = await (
                from a in contexto.Set<AchadoEntity>()
                join an in contexto.Set<AnaliseEntity>() on a.AnaliseId equals an.Id
                join f in contexto.Set<FluxoEntity>() on an.FluxoId equals f.Id
                join en in contexto.Set<EntregaEntity>() on f.EntregaId equals en.Id
                where en.AplicacaoId == aplicacaoId && a.ChaveDoTipo == chaveDoTipo && a.Severidade != SeveridadeAchado.Info
                orderby an.RecebidaEm descending, a.Id descending
                select new { a.Titulo, an.Fonte, a.RegraId, a.Severidade })
                .FirstOrDefaultAsync(cancellationToken);
            return achado is null ? null : new AchadoConhecido(achado.Titulo, achado.Fonte, achado.RegraId, achado.Severidade);
        }

        public async Task<OrigemDoPedido?> ResolverOrigemAsync(Guid entregaPublicId, Guid fluxoPublicId, long aplicacaoId, CancellationToken cancellationToken = default)
        {
            var origem = await (
                from f in contexto.Set<FluxoEntity>()
                join en in contexto.Set<EntregaEntity>() on f.EntregaId equals en.Id
                where f.PublicId == fluxoPublicId && en.PublicId == entregaPublicId && en.AplicacaoId == aplicacaoId
                select new { EntregaId = en.Id, FluxoId = f.Id })
                .FirstOrDefaultAsync(cancellationToken);
            return origem is null ? null : new OrigemDoPedido(origem.EntregaId, origem.FluxoId);
        }
    }
}
