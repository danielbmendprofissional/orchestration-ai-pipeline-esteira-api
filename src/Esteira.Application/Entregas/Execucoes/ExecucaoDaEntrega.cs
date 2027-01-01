using System.Globalization;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Entregas.Execucoes
{
    // Fatia: a pipeline do flag em produção dela; sem Fatia, a da Etapa (qa, hml ou prd).
    public sealed record AlvoDaExecucao(Guid EntregaId, Guid FluxoId, string? Etapa, string? Fatia);

    public sealed record ExecucaoDto(bool SoORegistroFalhou, bool PodeRegistrarDeNovo, IReadOnlyList<PassoDaExecucaoDto> Passos);

    public sealed record ObterExecucaoQuery(AlvoDaExecucao Alvo) : IRequest<Result<ExecucaoDto>>;

    public sealed record RegistrarResultadoDeNovoCommand(AlvoDaExecucao Alvo) : IRequest<Result>;

    public static class ExecucaoErros
    {
        public static readonly Erro NaoEncontrada = new("execucao.nao-encontrada", "Não há pipeline para mostrar aqui.", TipoErro.NotFound);
        public static readonly Erro SemPermissao = new("execucao.sem-permissao", "Você não pode registrar o resultado desta execução.", TipoErro.Forbidden);
        public static readonly Erro NadaARegistrar = new("execucao.nada-a-registrar", "Não há resultado pendente de registro nesta execução.", TipoErro.Conflict);
    }

    // A leitura da Entrega já decide quem vê e traz o link da pipeline: a execução parte dela.
    public sealed class ExecucaoDaEntregaHandler(ISender mediator, IProjetoNoGitLabQuery projetos, ILeitorDeExecucao leitor, Interfaces.Integracoes.IExecucoesDoGitLab gitlab)
        : IRequestHandler<ObterExecucaoQuery, Result<ExecucaoDto>>, IRequestHandler<RegistrarResultadoDeNovoCommand, Result>
    {
        private sealed record Achada(ProjetoNoGitLab Projeto, ExecucaoLida Lida, bool Pode);

        public async Task<Result<ExecucaoDto>> Handle(ObterExecucaoQuery request, CancellationToken cancellationToken)
        {
            var achada = await AcharAsync(request.Alvo, cancellationToken);
            return achada.IsSuccess
                ? Result<ExecucaoDto>.Sucesso(new ExecucaoDto(achada.Value.Lida.SoORegistroFalhou, achada.Value.Lida.SoORegistroFalhou && achada.Value.Pode, achada.Value.Lida.Passos))
                : Result<ExecucaoDto>.Falha([.. achada.Errors]);
        }

        public async Task<Result> Handle(RegistrarResultadoDeNovoCommand request, CancellationToken cancellationToken)
        {
            var achada = await AcharAsync(request.Alvo, cancellationToken);
            if (!achada.IsSuccess)
                return Result.Falha([.. achada.Errors]);

            var (projeto, lida, pode) = achada.Value;
            if (!pode)
                return Result.Falha(ExecucaoErros.SemPermissao);
            if (!lida.SoORegistroFalhou)
                return Result.Falha(ExecucaoErros.NadaARegistrar);

            foreach (var jobId in lida.JobsSemRegistro)
            {
                var retry = await gitlab.ReexecutarJobAsync(projeto.GrupoCaminho, projeto.ProjetoGitLabId, jobId, cancellationToken);
                if (!retry.IsSuccess)
                    return retry;
            }

            return Result.Sucesso();
        }

        private async Task<Result<Achada>> AcharAsync(AlvoDaExecucao alvo, CancellationToken ct)
        {
            var entrega = await mediator.Send(new ObterEntregaQuery(alvo.EntregaId), ct);
            if (!entrega.IsSuccess)
                return Result<Achada>.Falha([.. entrega.Errors]);

            var fluxo = entrega.Value.Fluxos.FirstOrDefault(f => f.Id == alvo.FluxoId);
            var fatia = alvo.Fatia?.Trim().ToUpperInvariant();
            var url = fatia is null
                ? fluxo?.Etapas.FirstOrDefault(e => e.Etapa == alvo.Etapa)?.PipelineUrl
                : fluxo?.FlagsDeProducao?.FirstOrDefault(f => f.Fatia == fatia)?.PipelineUrl;
            if (fluxo is null || !long.TryParse(url?.Split('/')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var pipelineId))
                return Result<Achada>.Falha(ExecucaoErros.NaoEncontrada);

            var projeto = await projetos.ObterAsync(fluxo.Projeto.Id, ct);
            if (projeto is null)
                return Result<Achada>.Falha(ExecucaoErros.NaoEncontrada);

            var lida = await leitor.LerAsync(projeto, pipelineId, ct);
            if (!lida.IsSuccess)
                return Result<Achada>.Falha([.. lida.Errors]);

            // Registrar de novo vale só para a Liberação, e para quem já pode mexer no flag.
            var permissoes = fluxo.Permissoes;
            var pode = fatia is not null
                && (permissoes.PodeDesligar == true || permissoes.PodeReaplicar == true || permissoes.PodeReexecutarLiberacao == true);
            return Result<Achada>.Sucesso(new Achada(projeto, lida.Value, pode));
        }
    }
}
