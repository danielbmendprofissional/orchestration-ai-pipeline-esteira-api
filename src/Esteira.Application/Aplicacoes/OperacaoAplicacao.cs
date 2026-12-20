namespace Esteira.Application.Aplicacoes
{
    public enum OperacaoAplicacao
    {
        // Papel qualquer ou MOR.
        Ver,
        // Analista ou MOR: Projetos, Ambientes, Destinos, dependências.
        EditarCadastro,
        // Aprovador técnico ou MOR: política de severidade.
        EditarPolitica,
        // Só MOR.
        GerenciarPapeis,
        // Só MOR: nome, sigla, ativa.
        EditarAplicacao,
        // Só MOR (X3): teto de custo dos agentes do CI.
        EditarTetoCusto,
        // Membro, Aprovador técnico ou MOR (P2): pedir o review de uma Fatia Em revisão.
        AbrirReview,
        // Aprovador técnico ou MOR (P2): aprovar ou reprovar uma Fatia Em revisão.
        DecidirFatia,
        // Membro ou MOR (E1): abrir uma Entrega.
        AbrirEntrega,
        // Papel qualquer ou MOR (E2b): pedir Exceção de um Achado.
        PedirExcecao,
        // Aprovador técnico ou MOR (E2b): aprovar, reprovar e revogar Exceção.
        DecidirExcecao,
        // Publicador ou MOR (E2b): aceitar em lote os Achados bloqueantes de uma Etapa.
        AceitarExcecaoEmLote,
        // Aprovador técnico ou MOR (E3): aprovar ou reprovar o qa e o hml de um Fluxo.
        AprovarEtapa,
        // Publicador ou MOR (E3): confirmar a produção.
        ConfirmarProducao,
        // Publicador ou MOR (E3): usar o Atalho (pular qa e hml de um Fluxo).
        UsarAtalho,
        // Publicador ou MOR (E4): Substituir o ocupante do hml por um Fluxo da fila.
        Substituir,
        // Aprovador técnico ou MOR (E4): Reexecutar a Etapa qa ou hml que falhou.
        Reexecutar,
        // Publicador ou MOR (E4): Reexecutar a Etapa prd que falhou.
        ReexecutarProducao,
        // Publicador ou MOR (E4b): corrigir o tipo da mudança (minor <-> major) antes de confirmar a produção.
        AlterarTipoDaMudanca,
        // Publicador ou MOR (E4b): reaplicar o rótulo de versão (imagem :X.Y.Z e tag git) que falhou.
        ReaplicarRotulo,
        // Membro, Aprovador técnico ou MOR (E5): editar e regenerar as Notas de entrega de um Fluxo.
        EditarNotas,
        // Aprovador de negócio ou MOR (E7): decidir a Liberação das Fatias de uma Entrega publicada.
        LiberarFatia,
        // Aprovador de negócio ou MOR (E7b): Excluir uma Fatia aguardando liberação (a limpeza é da E8b).
        ExcluirFatia,
        // Aprovador de negócio, Publicador ou MOR (E7): Desligar e Reaplicar o flag de uma Fatia em produção (resposta a um alerta).
        AlterarFlag,
        // Publicador ou MOR (E6): cancelar Fluxo ou Entrega (socorro; a regra de autoaprovação da E3 não se aplica).
        CancelarFluxo,
        // Publicador ou MOR (E6): Rollback de produção, Voltar a Entrega e Reexecutar o rollback.
        ReverterProducao
    }
}
