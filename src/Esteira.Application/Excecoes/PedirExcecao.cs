using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Excecoes;
using MediatR;

namespace Esteira.Application.Excecoes
{
    public sealed record AchadoDoPedido(string? ChaveDoTipo);

    // Campos anuláveis de propósito: a ausência vira `excecao.corpo-invalido` (422), não 400 genérico de binding.
    // Só `achado.chaveDoTipo` é lido do Achado: o resto (título, fonte, regra, severidade) vem do que a Esteira recebeu.
    public sealed record PedirExcecaoCommand(
        Guid? AplicacaoId, Guid? EntregaId, Guid? FluxoId, AchadoDoPedido? Achado, string? Tipo, IReadOnlyList<string>? Ambientes,
        DateOnly? ValidaAte, string? Motivo, Guid? RenovaId) : IRequest<Result<ExcecaoDetalheDto>>;

    // Pedir (spec 04-excecoes.md): qualquer papel na Aplicação ou MOR. Nada entra no log: motivo e título são texto de pessoa e de terceiro.
    public sealed class PedirExcecaoHandler(
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IExcecaoRepositorio repositorio, IExcecaoQuery query,
        IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario, TimeProvider relogio)
        : IRequestHandler<PedirExcecaoCommand, Result<ExcecaoDetalheDto>>
    {
        // Nome do índice único parcial (um pedido pendente por tipo de Achado na Aplicação).
        private const string IndicePedidoPendente = "IX_Excecao_AplicacaoId_ChaveDoTipo";

        public async Task<Result<ExcecaoDetalheDto>> Handle(PedirExcecaoCommand request, CancellationToken cancellationToken)
        {
            // 1. Forma do corpo (nada vai ao banco antes).
            if (request.AplicacaoId is null || string.IsNullOrWhiteSpace(request.Achado?.ChaveDoTipo) || request.ValidaAte is null
                || request.Ambientes is null || request.Ambientes.Count == 0 || request.Motivo is null)
                return ExcecaoErros.CorpoInvalido("Informe aplicacaoId, achado.chaveDoTipo, tipo, ambientes, validaAte e motivo.");
            if (!EnumKebab.TentarLer<TipoExcecao>(request.Tipo, out var tipo))
                return ExcecaoErros.CorpoInvalido("O tipo da Exceção deve ser falso-positivo ou risco-aceito.");
            var ambientes = new List<AmbienteDeploy>();
            foreach (var texto in request.Ambientes)
            {
                if (!EnumKebab.TentarLer<AmbienteDeploy>(texto, out var ambiente))
                    return ExcecaoErros.CorpoInvalido("Os Ambientes devem ser qa, hml ou producao.");
                ambientes.Add(ambiente);
            }

            // 2. Papel na Aplicação (a do corpo, resolvida uma vez): inexistente e sem acesso respondem igual.
            var aplicacaoId = await acesso.ResolverIdAsync(request.AplicacaoId.Value, cancellationToken);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;
            var autorizado = await autorizacao.AutorizarAsync(aplicacaoId.Value, OperacaoAplicacao.PedirExcecao, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result<ExcecaoDetalheDto>.Falha(
                    autorizado.Errors[0].Type == TipoErro.Forbidden ? [ExcecaoErros.SemPermissao] : autorizado.Errors.ToArray());

            // 3. Só se pede Exceção de um Achado que a Esteira recebeu; os dados do Achado são os dela, não os do corpo.
            var chave = request.Achado!.ChaveDoTipo!;
            var achado = await query.ObterAchadoConhecidoAsync(aplicacaoId.Value, chave, cancellationToken);
            if (achado is null)
                return ExcecaoErros.AchadoDesconhecido;

            long? entregaId = null, fluxoId = null;
            // Na renovação a origem vem da Exceção renovada (Renovar a copia): a do corpo não é lida.
            if (request.RenovaId is null && (request.EntregaId is not null || request.FluxoId is not null))
            {
                var origem = request.EntregaId is null || request.FluxoId is null
                    ? null
                    : await query.ResolverOrigemAsync(request.EntregaId.Value, request.FluxoId.Value, aplicacaoId.Value, cancellationToken);
                if (origem is null)
                    return ExcecaoErros.CorpoInvalido("A Entrega e o Fluxo devem existir na Aplicação.");
                (entregaId, fluxoId) = (origem.EntregaId, origem.FluxoId);
            }

            var em = relogio.GetUtcNow().UtcDateTime;
            var pessoa = new PessoaDaExcecao(usuario.Id, usuario.Nome);
            var pedido = new NovoPedidoDeExcecao(
                aplicacaoId.Value, chave, achado.Titulo, achado.Fonte, achado.RegraId, achado.Severidade,
                tipo, ambientes, request.ValidaAte.Value, request.Motivo, null, entregaId, fluxoId);

            Result<ExcecaoEntity> criada;
            if (request.RenovaId is null)
                criada = ExcecaoEntity.Pedir(pedido, pessoa, em);
            else
            {
                // Renovar é um pedido novo ligado a uma Exceção ativa da MESMA Aplicação (outra = o mesmo 404).
                var renovada = await repositorio.ObterAsync(request.RenovaId.Value, cancellationToken);
                if (renovada is null || renovada.AplicacaoId != aplicacaoId.Value || renovada.ChaveDoTipo != chave)
                    return ExcecaoErros.NaoEncontrada;
                criada = renovada.Renovar(pessoa, tipo, ambientes, request.ValidaAte.Value, request.Motivo, em);
            }

            if (!criada.IsSuccess)
                return Result<ExcecaoDetalheDto>.Falha(criada.Errors.Select(Como422).ToArray());
            var excecao = criada.Value;

            await repositorio.AdicionarAsync(excecao, cancellationToken);
            auditoria.Registrar("Excecao", excecao.PublicId, AcaoAuditoria.Criou, null, Estado(excecao),
                new DadosDoRegistro(excecao.AplicacaoId, CategoriaAuditoria.Excecao, Verbo: request.RenovaId is null ? "pediu a Exceção" : "pediu a renovação da Exceção",
                    ObjetoCodigo: excecao.ChaveDoTipo, Motivo: excecao.Motivo));

            try
            {
                await uow.SaveChangesAsync();
            }
            catch (ViolacaoDeUnicidadeException ex) when (ex.Restricao == IndicePedidoPendente)
            {
                return ExcecaoErros.PedidoPendenteExiste;
            }

            var detalhe = await query.ObterAsync(excecao.PublicId, DateOnly.FromDateTime(em), cancellationToken);
            return detalhe is null ? ExcecaoErros.NaoEncontrada : Result<ExcecaoDetalheDto>.Sucesso(detalhe);
        }

        // Regras de conteúdo do corpo respondem 422 (a mesma família de achado-desconhecido); o domínio não conhece HTTP.
        private static Erro Como422(Erro erro)
            => erro.Code == "excecao.corpo-invalido" ? ExcecaoErros.CorpoInvalido(erro.Message) : erro;

        internal static object Estado(ExcecaoEntity e) => new
        {
            estado = EnumKebab.Texto(e.Estado),
            tipo = EnumKebab.Texto(e.Tipo),
            ambientes = e.Ambientes.Select(a => EnumKebab.Texto(a)).ToArray(),
            validaAte = e.ValidaAte.ToString("yyyy-MM-dd"),
            origem = EnumKebab.Texto(e.Origem),
            ordenadaPor = e.OrdenadaPor,
            autoaprovacao = e.Autoaprovacao
        };
    }
}
