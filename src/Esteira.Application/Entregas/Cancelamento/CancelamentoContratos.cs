using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Cancelamento
{
    // Só vale quando a Entrega tem outro Fluxo vivo: cancelar tudo ou o Fluxo que fica passa para uma Entrega própria.
    public enum EscopoDoCancelamento { EntregaInteira, Desvincular }

    // Quem cancelou (Sub e nome da pessoa): vai no Fluxo e em cada CancelamentoDeFatia.
    public sealed record AutorDoCancelamento(string Sub, string Nome);

    // E6.2 (spec 11): Cancelamento de Fluxo e de Entrega. Chamado DENTRO da transação de quem decide (o handler), nunca do controller.
    // Nada é gravado quando devolve falha: todas as recusas saem antes de qualquer escrita.
    public interface ICancelamentoDeFluxo
    {
        Task<Result> CancelarFluxoAsync(
            ContextoDaOrquestracao contexto, EntregaEntity entrega, FluxoEntity fluxo, DestinoDoCodigo destino, string? motivo,
            EscopoDoCancelamento? escopo, AutorDoCancelamento autor, CancellationToken cancellationToken = default);

        // Cancela a Entrega inteira: todos os Fluxos vivos com o mesmo destino e motivo.
        Task<Result> CancelarEntregaAsync(
            ContextoDaOrquestracao contexto, EntregaEntity entrega, DestinoDoCodigo destino, string? motivo,
            AutorDoCancelamento autor, CancellationToken cancellationToken = default);
    }

    // Escrita do CancelamentoDeFatia (EsteiraContext; o SaveChanges é do IUnitOfWork) e a leitura que a Abertura precisa.
    public interface ICancelamentoDeFatiaRepositorio
    {
        Task AdicionarAsync(CancelamentoDeFatiaEntity cancelamento, CancellationToken cancellationToken = default);

        // Dos códigos dados, os que têm CancelamentoDeFatia aberto (`reverter`) na Aplicação: ficam fora da seleção de Entrega nova.
        Task<IReadOnlyList<string>> CodigosAbertosAsync(long aplicacaoId, IReadOnlyCollection<string> codigos, CancellationToken cancellationToken = default);
    }

    public static class CancelamentoErros
    {
        public static readonly Erro EscopoObrigatorio = new(
            "cancelamento.escopo-obrigatorio", "A Entrega tem outro Fluxo vivo: escolha cancelar a Entrega inteira ou desvincular o outro Fluxo.", TipoErro.Failure);
        public static readonly Erro Dependente = new(
            "cancelamento.dependente", "O Fluxo que ficaria depende do cancelado: cancele a Entrega inteira.", TipoErro.Conflict);
        public static readonly Erro DestinoInvalido = new(
            "cancelamento.destino-invalido", "O destino do código deve ser `reverter` ou `absorver`.", TipoErro.Validation);
        public static readonly Erro MotivoInvalido = new(
            "cancelamento.motivo-invalido", $"O motivo precisa ter de {FluxoEntity.MotivoMinimo} a {FluxoEntity.MotivoMaximo} caracteres.", TipoErro.Validation);
        public static readonly Erro EscopoInvalido = new(
            "cancelamento.escopo-invalido", "O escopo deve ser `entrega-inteira` ou `desvincular`.", TipoErro.Validation);
        public static readonly Erro FluxoInvalido = new(
            "cancelamento.fluxo-invalido", "Não há Fluxo vivo para cancelar.", TipoErro.Conflict);
    }

    // Recusas (fluxo inválido, escopo, dependência, motivo, destino) saem todas antes de qualquer escrita. Depois delas: o domínio cancela
    // cada Fluxo (token de concorrência nas Etapas), registra o destino por Fatia e só então a orquestração (Ação do bot, filas, ocupação).
    public sealed class CancelamentoDeFluxo(
        IOrquestradorDoFluxo orquestrador, ICancelamentoDeFatiaRepositorio fatias, IEntregaRepositorio entregas, IProjetoRepositorio projetos,
        ILiberacaoRepositorio liberacoes, IRollbackRepositorio rollbacks, IUnitOfWork uow,
        IAuditoria auditoria, TimeProvider relogio) : ICancelamentoDeFluxo
    {
        public async Task<Result> CancelarFluxoAsync(
            ContextoDaOrquestracao contexto, EntregaEntity entrega, FluxoEntity fluxo, DestinoDoCodigo destino, string? motivo,
            EscopoDoCancelamento? escopo, AutorDoCancelamento autor, CancellationToken cancellationToken = default)
        {
            var texto = Validar(destino, motivo);
            if (!texto.IsSuccess)
                return Result.Falha([.. texto.Errors]);

            var pode = fluxo.PodeCancelar();
            if (!pode.IsSuccess)
                return pode;

            var outros = entrega.Fluxos.Where(f => f.Id != fluxo.Id && f.Vivo).ToList();
            if (outros.Count == 0)
                return await ExecutarAsync(contexto, entrega, [fluxo], [], destino, texto.Value, autor, cancellationToken);

            if (escopo is null)
                return Result.Falha(CancelamentoErros.EscopoObrigatorio);

            if (escopo == EscopoDoCancelamento.EntregaInteira)
            {
                foreach (var outro in outros)
                {
                    var podeOutro = outro.PodeCancelar();
                    if (!podeOutro.IsSuccess)
                        return podeOutro;
                }

                return await ExecutarAsync(contexto, entrega, [fluxo, .. outros], [], destino, texto.Value, autor, cancellationToken);
            }

            var dependencias = (await projetos.DependenciasDaAplicacaoAsync(entrega.AplicacaoId, cancellationToken))
                .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
            if (RegrasDoCancelamento.AlgumDependeDoCancelado(fluxo.ProjetoId, outros.Select(f => f.ProjetoId), dependencias))
                return Result.Falha(CancelamentoErros.Dependente);

            return await ExecutarAsync(contexto, entrega, [fluxo], outros, destino, texto.Value, autor, cancellationToken);
        }

        public async Task<Result> CancelarEntregaAsync(
            ContextoDaOrquestracao contexto, EntregaEntity entrega, DestinoDoCodigo destino, string? motivo,
            AutorDoCancelamento autor, CancellationToken cancellationToken = default)
        {
            var texto = Validar(destino, motivo);
            if (!texto.IsSuccess)
                return Result.Falha([.. texto.Errors]);

            var vivos = entrega.Fluxos.Where(f => f.Vivo).ToList();
            if (vivos.Count == 0)
                return Result.Falha(CancelamentoErros.FluxoInvalido);

            foreach (var vivo in vivos)
            {
                var pode = vivo.PodeCancelar();
                if (!pode.IsSuccess)
                    return pode;
            }

            return await ExecutarAsync(contexto, entrega, vivos, [], destino, texto.Value, autor, cancellationToken);
        }

        private static Result<string> Validar(DestinoDoCodigo destino, string? motivo)
        {
            if (!Enum.IsDefined(destino))
                return Result<string>.Falha(CancelamentoErros.DestinoInvalido);

            var texto = (motivo ?? string.Empty).Trim();
            return texto.Length is < FluxoEntity.MotivoMinimo or > FluxoEntity.MotivoMaximo
                ? Result<string>.Falha(CancelamentoErros.MotivoInvalido)
                : Result<string>.Sucesso(texto);
        }

        private async Task<Result> ExecutarAsync(
            ContextoDaOrquestracao contexto, EntregaEntity entrega, IReadOnlyList<FluxoEntity> cancelados, IReadOnlyList<FluxoEntity> desvinculados,
            DestinoDoCodigo destino, string motivo, AutorDoCancelamento autor, CancellationToken ct)
        {
            var agora = relogio.GetUtcNow().UtcDateTime;
            var escopo = desvinculados.Count > 0 ? "desvincular" : cancelados.Count > 1 ? "entrega-inteira" : "unico";

            // Primeiro o domínio de todos (duas fases, como o Superado): a liberação de um nunca promove outro que também está sendo cancelado.
            foreach (var fluxo in cancelados)
            {
                var feito = fluxo.Cancelar(destino, motivo, autor.Sub, autor.Nome, agora);
                if (!feito.IsSuccess)
                    return feito;

                foreach (var fatia in fluxo.Fatias)
                {
                    var registro = CancelamentoDeFatiaEntity.Criar(entrega.AplicacaoId, fatia.CodigoFatia, fluxo.Id, destino, motivo, autor.Sub, autor.Nome, agora);
                    if (!registro.IsSuccess)
                        return Result.Falha([.. registro.Errors]);
                    await fatias.AdicionarAsync(registro.Value, ct);
                }
            }

            foreach (var fluxo in cancelados)
            {
                var orquestrado = await orquestrador.AoCancelarAsync(contexto, fluxo, ct);
                if (!orquestrado.IsSuccess)
                    return orquestrado;

                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                    new { acao = "cancelou", destino = EnumKebab.Texto(destino), escopo },
                    new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Entrega, Origem: contexto.Origem, UsuarioNome: autor.Nome,
                        Verbo: "Cancelou o Fluxo", ObjetoCodigo: EnumKebab.Texto(destino), Motivo: motivo));
            }

            if (desvinculados.Count > 0)
            {
                var nova = entrega.Desvincular([.. desvinculados]);
                await entregas.AdicionarAsync(nova, ct);
                // O Id da Entrega nova só o banco dá (dentro da transação de quem chamou): a Liberação das Fatias e o rollback aberto de cada Fluxo
                // desvinculado passam a segui-la, senão a decisão do flag e o rollback (que casam por EntregaId) olhariam a Entrega cancelada.
                await uow.SaveChangesAsync();
                var daOrigem = await liberacoes.ListarDaEntregaAsync(entrega.Id, ct);
                foreach (var fluxo in desvinculados)
                {
                    foreach (var codigo in fluxo.Fatias.Select(f => f.CodigoFatia.ToUpperInvariant()).ToHashSet())
                        daOrigem.FirstOrDefault(l => l.CodigoFatia == codigo)?.PassarParaEntrega(nova.Id);

                    if (await rollbacks.ObterAbertoDoProjetoAsync(fluxo.ProjetoId, ct) is { } aberto && aberto.FluxoRevertidoId == fluxo.Id)
                        aberto.PassarParaEntrega(nova.Id);
                }

                foreach (var fluxo in desvinculados)
                    auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                        new { acao = "desvinculou", entregaOrigem = entrega.PublicId, nova = nova.PublicId },
                        new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Entrega, Origem: contexto.Origem, UsuarioNome: autor.Nome,
                            Verbo: "Desvinculou o Fluxo para uma Entrega própria", Motivo: motivo));
            }

            // O encerramento decide sobre o estado lido aqui: toca a Entrega para que duas transações que cancelam Fluxos diferentes conflitem.
            entregas.Tocar(entrega);
            entrega.EncerrarSeCancelada();
            return Result.Sucesso();
        }
    }
}
