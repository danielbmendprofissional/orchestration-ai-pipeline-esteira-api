namespace Esteira.Application.Entregas
{
    // Flag `Features:E1b` (só `true` liga; ausente = desligado), lida da configuração a cada uso.
    public interface IOpcoesDaEntrega
    {
        bool E1bLigada { get; }

        // `Features:E1a` (só `true` liga; ausente = desligado): o Painel só consulta as Entregas abertas (entregaId, aba prontas) com ela ligada.
        bool E1aLigada => false;

        // `Features:E8` (só `true` liga; ausente = desligado): Excluir a Fatia Pronta para Entrega. Só vale com `E1a`, `E7b`, `E7`, `E4` e `P1` ligadas.
        bool E8Ligada => false;

        // `Features:E8b` (só `true` liga; ausente = desligado): limpeza pendente, prazo por Aplicação e lembrete. Só vale com `A1`, `E8` (e as dela) ligadas.
        bool E8bLigada => false;

        // `Limpeza:IntervaloDoLembreteMinutos` (padrão 360): cadência do lembrete semanal do bot na issue de limpeza (E8b).
        int IntervaloDoLembreteDeLimpezaMinutos => 360;
    }
}

namespace Esteira.Application.Entregas
{
    // Flag `Features:E4` (só `true` liga; ausente = desligado), lida da configuração a cada uso. Provisória até a E4.5 (que também
    // liga/desliga as rotas): aqui só decide se a abertura da Entrega recusa a `main` vermelha e dispara o Fluxo.
    public interface IOpcoesDaOrquestracao
    {
        bool E4Ligada { get; }

        // `Orquestracao:PrazoDaReexecucaoMinutos` (padrão 15): quanto uma Reexecução confirmada pode ficar sem a nova pipeline chegar à Etapa
        // (esteira-abrir) antes de a trava soltar e a Etapa poder ser reexecutada de novo.
        int PrazoDaReexecucaoMinutos => 15;

        // `Orquestracao:IntervaloDaReconciliacaoSegundos` (padrão 300): intervalo da varredura que libera a produção ocupada por Fluxo terminal.
        int IntervaloDaReconciliacaoSegundos => 300;

        // `Orquestracao:ReaproveitarArtefatoNoQa` (padrão desligada): o Reexecutar do qa reaproveita a imagem (`promocao`) em vez de reconstruí-la.
        // Depende do `promocao` do template aceitar `PIPELINE_ENV=qa` (template-ci#2).
        bool ReaproveitarArtefatoNoQa => false;

        // `Features:E4b` (só `true` liga; ausente = desligado): número X.Y.Z na reserva da produção. Só vale com `Features:E4` ligada.
        bool E4bLigada => false;

        // `Features:E5` (só `true` liga; ausente = desligado): Notas de entrega. Só vale com `Features:E4` ligada.
        bool E5Ligada => false;

        // `Features:X4` (só `true` liga; ausente = desligado): backups pré-publicação (o `backup` do esteira-resultado e a leitura).
        bool X4Ligada => false;

        // `Features:E7` (só `true` liga; ausente = desligado): Liberação e flags de produção. Só vale com `Features:E4` ligada.
        bool E7Ligada => false;

        // `Features:E6` (só `true` liga; ausente = desligado): Cancelamento e Rollback. Só vale com `Features:E4` ligada. Desligada, a Esteira se comporta como na E7.
        bool E6Ligada => false;

        // `Features:E3c` (hotfix): a lista de Entregas mostra o filtro e a contagem de hotfix.
        bool E3cLigada => false;

        // `Features:E7b` (só `true` liga; ausente = desligado): Aguardando liberação. Só vale com `Features:E7` (e E4) ligada.
        bool E7bLigada => false;

        // `Flags:IntervaloDeLeituraMinutos` (padrão 15): de quanto em quanto tempo o leitor de divergência lê o estado real dos flags de produção.
        int IntervaloDeLeituraDeFlagsMinutos => 15;
        string RepositorioDeDeploy => string.Empty;
        string BranchDeDeploy => "main";
    }
}
