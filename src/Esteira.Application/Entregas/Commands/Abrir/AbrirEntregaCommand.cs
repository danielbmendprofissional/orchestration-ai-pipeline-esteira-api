using Esteira.Application.Common.Extensions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Transaction;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using MassTransit;
using MediatR;

namespace Esteira.Application.Entregas.Commands.Abrir
{
    public sealed record FatiaParaAbrir(string Codigo, bool ComFlag, bool ComContract = false);

    public sealed record FluxoParaAbrir(Guid ProjetoId, TipoMudanca TipoMudanca, IReadOnlyList<FatiaParaAbrir> Fatias);

    // Sem rota HTTP (E1): quem chama é a E1a. `Nome` (E1a) é opcional: nulo = chamadas e Entregas antigas. Devolve o PublicId da Entrega aberta.
    // ITransactionRequest: com Features:E4 a Entrega, o SHA e as Ações do bot (outbox) vão numa transação só (E4.2).
    // `ReservarFatias` (E1a.4): a abertura por seleção pede, dentro da transação, o bloqueio da Aplicação e a rechecagem das Fatias em Entrega.
    public sealed record AbrirEntregaCommand(Guid AplicacaoId, IReadOnlyList<FluxoParaAbrir> Fluxos, string? Nome = null, bool ReservarFatias = false,
        bool RollbackConfirmado = false)
        : IRequest<Result<Guid>>, ITransactionRequest;

    public sealed class AbrirEntregaHandler(
        IAcessoAplicacaoQuery acesso,
        IAutorizacaoAplicacao autorizacao,
        IAplicacaoRepositorio aplicacoes,
        IProjetoRepositorio projetos,
        IPessoaRepositorio pessoas,
        IEntregaRepositorio entregas,
        IUsuarioAtual usuario,
        IAuditoria auditoria,
        TimeProvider relogio,
        IGitLab? gitlab = null,
        IAcaoBotRepositorio? acoes = null,
        IUnitOfWork? uow = null,
        IPublishEndpoint? publicador = null,
        IOpcoesDaOrquestracao? orquestracao = null,
        IConsultasDaOrquestracao? consultas = null,
        Esteira.Application.Entregas.Cancelamento.ICancelamentoDeFatiaRepositorio? cancelamentos = null,
        Esteira.Application.Entregas.Rollback.IRollbackRepositorio? rollbacks = null,
        IReservaDeFatias? reserva = null,
        IFatiaExcluidaRepositorio? exclusoesDeFatias = null,
        IOpcoesDaEntrega? opcoesDaEntrega = null) : IRequestHandler<AbrirEntregaCommand, Result<Guid>>
    {
        private static readonly Erro SemPermissao = new(
            "entrega.sem-permissao", "Só Membro da Aplicação ou MOR abre uma Entrega.", TipoErro.Forbidden);

        private const string RefPrincipal = "main";
        private const string CodigoSemVerde = "gitlab.sem-pipeline-verde";

        private static readonly Erro ProjetoInvalido = new(
            "entrega.projeto-invalido", "O Projeto não pertence à Aplicação ou está inativo.", TipoErro.Validation);

        private static Result<Guid> FluxoParadoErro(FluxoParado parado) => Result<Guid>.Falha(new Erro(
            "entrega.projeto-com-fluxo-parado",
            $"O Fluxo {parado.FluxoPublicId} da Entrega {parado.EntregaPublicId} está parado ({EnumKebab.Texto(parado.Estado)}) no "
                + $"{(parado.Ambiente == AmbienteDeploy.Hml ? "hml" : "produção")}; Reexecutar a Etapa ({(parado.Ambiente == AmbienteDeploy.Hml ? "Aprovador técnico" : "Publicador")} ou MOR) ou o Atalho (Publicador ou MOR) destravam. Só depois uma Entrega nova pode tocar o Projeto.",
            TipoErro.Conflict));

        public async Task<Result<Guid>> Handle(AbrirEntregaCommand request, CancellationToken cancellationToken)
        {
            var id = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (id is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.AbrirEntrega))
                return SemPermissao;

            var aplicacao = await aplicacoes.ObterAsync(id.Value, cancellationToken);
            if (aplicacao is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            // E1a.4: duas aberturas com a mesma Fatia: o lock da Aplicação serializa; a segunda relê as Fatias em Entrega depois do commit da primeira.
            if (request.ReservarFatias)
            {
                if (reserva is null)
                    throw new InvalidOperationException("ReservarFatias exige IReservaDeFatias registrada; abrir sem o lock permitiria Entregas duplicadas.");

                var codigos = request.Fluxos.SelectMany(f => f.Fatias ?? []).Select(f => f.Codigo.ToUpperInvariant()).Distinct().ToList();
                var ocupadas = await reserva.TravarEListarEmEntregaAsync(id.Value, codigos, cancellationToken);
                if (ocupadas.Count > 0)
                    return Result<Guid>.Falha(AberturaDeEntrega.FatiaEmEntrega(ocupadas[0]));

                // E8.5 (critério 10): Excluir × Abrir. Com o lock da Aplicação, a abertura relê as exclusões gravadas pelo Excluir que acabou de commitar.
                if (opcoesDaEntrega?.E8Ligada == true && exclusoesDeFatias is not null)
                    foreach (var codigo in codigos)
                        if (await exclusoesDeFatias.ObterAsync(id.Value, codigo, cancellationToken) is not null)
                            return Result<Guid>.Falha(new Erro("entrega.fatia-nao-pronta",
                                $"A Fatia {codigo} não está Pronta para Entrega.", TipoErro.Conflict));
            }

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return DecisaoErros.PessoaNaoRegistrada;

            var fluxos = new List<FluxoDaEntrega>();
            foreach (var item in request.Fluxos)
            {
                var projeto = await projetos.ObterPorPublicIdAsync(item.ProjetoId, cancellationToken);
                if (projeto is null)
                    return ProjetoInvalido;

                var qa = await projetos.ObterAmbienteAsync(projeto.Id, AmbienteDeploy.Qa, cancellationToken);
                fluxos.Add(new FluxoDaEntrega(
                    projeto, qa?.Habilitado ?? false, item.TipoMudanca,
                    (item.Fatias ?? []).Select(f => new FatiaDaEntrega(f.Codigo, f.ComFlag, f.ComContract)).ToList()));
            }

            var entrega = EntregaEntity.Abrir(aplicacao, pessoa, fluxos, relogio.GetUtcNow().UtcDateTime, request.Nome);
            if (!entrega.IsSuccess)
                return Result<Guid>.Falha(entrega.Errors.ToArray());

            // E6.2 (critério 3): Fatia cancelada com destino `reverter` espera a limpeza (E8/E8b): fora da seleção de Entrega nova.
            if (orquestracao?.E6Ligada == true && cancelamentos is not null)
            {
                var codigos = request.Fluxos.SelectMany(f => f.Fatias ?? []).Select(f => f.Codigo.Trim().ToUpperInvariant()).Distinct().ToList();
                var abertos = codigos.Count == 0 ? [] : await cancelamentos.CodigosAbertosAsync(id.Value, codigos, cancellationToken);
                if (abertos.Count > 0)
                    return Result<Guid>.Falha(new Erro("entrega.fatia-a-limpar",
                        $"A Fatia {string.Join(", ", abertos.OrderBy(c => c, StringComparer.Ordinal))} foi cancelada com destino `reverter` e a limpeza dela ainda não terminou.",
                        TipoErro.Conflict));
            }

            // E6.5 (critério 14): Projeto em rollback (rodando ou falho) não recebe Entrega nova. Concluído e sem publicação depois, a
            // Entrega abre com a confirmação de que a causa foi corrigida (a `main` ainda contém o que foi revertido). O hotfix é da E3c.
            var confirmados = new List<(ProjetoEntity Projeto, Esteira.Domain.Entregas.RollbackDoProjetoEntity Rollback)>();
            if (orquestracao?.E6Ligada == true && rollbacks is not null)
                foreach (var projeto in fluxos.Select(f => f.Projeto).Where(p => !p.DaPropriaEsteira).DistinctBy(p => p.Id))
                {
                    var rollback = await rollbacks.ObterAbertoDoProjetoAsync(projeto.Id, cancellationToken);
                    if (rollback is null)
                        continue;
                    if (rollback.Trava)
                        return Result<Guid>.Falha(new Erro("entrega.projeto-em-rollback",
                            $"O Projeto {projeto.Nome} está em rollback: espere o rollback terminar (ou reexecute, se falhou) antes de abrir uma Entrega.", TipoErro.Conflict));
                    if (!request.RollbackConfirmado)
                        return Result<Guid>.Falha(new Erro("entrega.rollback-sem-confirmacao",
                            $"Houve rollback em {projeto.Nome} e nada foi publicado depois: confirme que o que causou o rollback já foi corrigido na main.", TipoErro.Conflict));
                    confirmados.Add((projeto, rollback));
                }

            // E4.2: com Features:E4, a `main` de cada Projeto do esquema precisa de pipeline verde ANTES de gravar qualquer coisa.
            var disparos = new List<(FluxoEntity Fluxo, ProjetoEntity Projeto)>();
            if (orquestracao is { E4Ligada: true } && gitlab is not null)
            {
                // E4.7 (critério 23): Projeto com Fluxo parado no hml ou na produção não recebe Entrega nova (a abertura de hotfix não passa por aqui).
                var tocados = entrega.Value.Fluxos
                    .Select(f => fluxos.Single(x => x.Projeto.Id == f.ProjetoId).Projeto)
                    .Where(p => !p.DaPropriaEsteira).Select(p => p.Id).Distinct().ToArray();
                if (consultas is not null && tocados.Length > 0
                    && await consultas.ObterFluxoParadoAsync(tocados, cancellationToken) is { } parado)
                    return FluxoParadoErro(parado);

                // X6 (critério 10): os SHAs verdes são pedidos em paralelo. Só o HTTP do GitLab: nenhuma leitura de banco aqui dentro.
                var doEsquema = entrega.Value.Fluxos
                    .Select(f => (Fluxo: f, Projeto: fluxos.Single(x => x.Projeto.Id == f.ProjetoId).Projeto))
                    .Where(x => !x.Projeto.DaPropriaEsteira).ToList();
                var verdes = await Task.WhenAll(doEsquema.Select(x => gitlab.ObterUltimoShaVerdeAsync(
                    aplicacao.GrupoGitLabCaminho, x.Projeto.ProjetoGitLabId, RefPrincipal, cancellationToken)));

                // Na ordem dos Fluxos: com mais de uma recusa, vale a do primeiro.
                foreach (var ((fluxo, projeto), verde) in doEsquema.Zip(verdes))
                {
                    if (!verde.IsSuccess)
                        return verde.Errors[0].Code == CodigoSemVerde
                            ? Result<Guid>.Falha(new Erro("entrega.main-vermelha", verde.Errors[0].Message, TipoErro.Conflict))
                            : Result<Guid>.Falha(verde.Errors.ToArray());

                    var registrado = fluxo.RegistrarSha(verde.Value);
                    if (!registrado.IsSuccess)
                        return Result<Guid>.Falha(registrado.Errors.ToArray());

                    disparos.Add((fluxo, projeto));
                }
            }

            await entregas.AdicionarAsync(entrega.Value, cancellationToken);
            auditoria.Registrar("Entrega", entrega.Value.PublicId, AcaoAuditoria.Criou, null,
                new { entrega.Value.AplicacaoId, Situacao = EnumKebab.Texto(entrega.Value.Situacao), Fluxos = fluxos.Count },
                new DadosDoRegistro(id.Value, CategoriaAuditoria.Entrega, ObjetoCodigo: entrega.Value.PublicId.ToString()));

            foreach (var (projeto, rollback) in confirmados)
                auditoria.Registrar("Entrega", entrega.Value.PublicId, AcaoAuditoria.Alterou, null,
                    new { acao = "confirmou-correcao-do-rollback", Projeto = projeto.Nome, rollback.ShaAlvo, rollback.Motivo },
                    new DadosDoRegistro(id.Value, CategoriaAuditoria.Entrega,
                        Verbo: $"Confirmou que a causa do rollback de {projeto.Nome} foi corrigida", ObjetoCodigo: entrega.Value.PublicId.ToString()));

            if (disparos.Count > 0 && acoes is not null && uow is not null && publicador is not null)
            {
                // A Ação aponta para o Fluxo: o Id vem do banco, dentro desta mesma transação (o Commit do behavior fecha tudo).
                await uow.SaveChangesAsync();
                // ADR-0028: o front espera a API desta Entrega; o LiberadorDoQaDependente dispara quando o deploy dela no qa termina.
                var ordem = await projetos.DependenciasDaAplicacaoAsync(aplicacao.Id, cancellationToken) ?? [];
                var tocadosAgora = disparos.Select(d => d.Projeto.Id).ToHashSet();
                foreach (var (fluxo, projeto) in disparos.Where(d => !ordem.Any(a => a.ProjetoId == d.Projeto.Id && tocadosAgora.Contains(a.DependeDeProjetoId))))
                {
                    var acao = AcaoBotEntity.CriarDeFluxo(
                        aplicacao.Id, projeto.Id, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa,
                        fluxo.Etapa(EtapaDoFluxo.Qa).TentativasDeDisparo, pessoa.Id, relogio.GetUtcNow().UtcDateTime);
                    if (!acao.IsSuccess)
                        return Result<Guid>.Falha(acao.Errors.ToArray());

                    await acoes.AdicionarAsync(acao.Value, cancellationToken);
                    await publicador.Publish(
                        new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(acao.Value.Tipo), string.Empty, acao.Value.ChaveIdempotencia),
                        cancellationToken);
                }
            }

            return Result<Guid>.Sucesso(entrega.Value.PublicId);
        }
    }
}
