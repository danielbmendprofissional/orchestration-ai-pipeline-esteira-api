namespace Esteira.Domain.Entregas
{
    // Escrita do agregado Entrega (EsteiraContext). O SaveChanges é do IUnitOfWork.
    public interface IEntregaRepositorio
    {
        Task AdicionarAsync(EntregaEntity entrega, CancellationToken cancellationToken = default);

        // Com Fluxos e Fatias (tracking).
        Task<EntregaEntity?> ObterPorPublicIdAsync(Guid entregaPublicId, CancellationToken cancellationToken = default);

        // O Fluxo pelo PublicId (com Fatias, tracking); quem chama confere EntregaId e Projeto.
        Task<FluxoEntity?> ObterFluxoPorPublicIdAsync(Guid fluxoPublicId, CancellationToken cancellationToken = default);

        // O SHA hoje gravado no banco para o Fluxo (sem tracking): usado após conflito de concorrência, para saber o que o vencedor gravou.
        Task<string?> ObterShaGravadoDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // Se o Fluxo já está Superado no banco (sem tracking): o entity em memória não vê o Superado que outra transação gravou.
        Task<bool> FluxoSuperadoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // E4 review r9: a Etapa qa do Fluxo está `pulada` no banco agora (o Atalho pode ter gravado depois de o Fluxo ser lido). Sem tracking.
        Task<bool> QaPuladoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // Webhook (E1b): a Etapa (tracking) que guardou esta pipeline, só entre os Fluxos do Projeto. Nunca por SHA nem ref.
        Task<EtapaDaPipeline?> ObterEtapaPorPipelineAsync(long projetoId, long pipelineGitLabId, CancellationToken cancellationToken = default);

        // Relê a Etapa do banco (após conflito de concorrência): o estado do vencedor substitui o valor local.
        Task RecarregarAsync(EtapaFluxoEntity etapa, CancellationToken cancellationToken = default);

        // E4: marca a linha da Entrega como escrita (a versão dela muda no commit). Quem decide encerrá-la a partir do estado dos Fluxos
        // toca a Entrega, para que duas transações que superam Fluxos diferentes dela conflitem em vez de nenhuma ver o outro Superado.
        void Tocar(EntregaEntity entrega);

        // E4b: marca a Etapa como escrita (a versão dela muda no commit), para que quem decide a partir do estado dela (Alterar tipo vs Confirmar
        // na `prd`) conflite com quem a grava em vez de nenhum ver o outro.
        void TocarEtapa(EtapaFluxoEntity etapa);

        // E4.2: o Fluxo pelo Id (tracking, com Etapas e Fatias) e o PublicId da Entrega dele, para o consumer do `disparar-fluxo`.
        Task<FluxoParaDisparo?> ObterFluxoParaDisparoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // E4b.2: os `Versao` gravados (não nulos) nos Fluxos do Projeto, inclusive de Fluxos revertidos ou com deploy falho. Sem tracking.
        Task<IReadOnlyList<string>> ListarVersoesDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default);
    }

    // E1a.4: reserva das Fatias na abertura da Entrega (EsteiraContext, na transação do command).
    public interface IReservaDeFatias
    {
        // Bloqueia a Aplicação até o fim da transação (advisory lock) e devolve, em maiúsculo, os códigos que já estão numa Entrega
        // aberta (Fluxo não Superado). Quem chega depois do vencedor espera o lock e enxerga a Entrega dele.
        Task<IReadOnlyList<string>> TravarEListarEmEntregaAsync(long aplicacaoId, IReadOnlyList<string> codigos, CancellationToken cancellationToken = default);
    }

    // A Etapa achada pela pipeline e os identificadores públicos do Fluxo e da Entrega, para o evento.
    public sealed record EtapaDaPipeline(EtapaFluxoEntity Etapa, Guid FluxoPublicId, Guid EntregaPublicId);

    public sealed record FluxoParaDisparo(FluxoEntity Fluxo, Guid EntregaPublicId);
}
