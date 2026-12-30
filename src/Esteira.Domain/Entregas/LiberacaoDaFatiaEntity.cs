using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (aguardando, liberando, liberada, falha-ao-liberar, excluida, liberada-em-parte).
    // LiberadaEmParte (ADR-0029): a API está ligada e o front ficou para depois.
    public enum EstadoLiberacao { Aguardando, Liberando, Liberada, FalhaAoLiberar, Excluida, LiberadaEmParte }

    // E7 (spec 09-liberacao-e-flags.md, "Dados"): uma linha por Aplicação e Fatia. Nasce `aguardando` (com flag) ou `liberada`
    // (sem flag, sem pipeline) quando o último Fluxo da Fatia conclui a produção. A unicidade AplicacaoId+CodigoFatia é o índice único do banco.
    public sealed class LiberacaoDaFatiaEntity : EntityBase
    {
        private LiberacaoDaFatiaEntity() { }

        public long AplicacaoId { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public long EntregaId { get; private set; }
        public EstadoLiberacao Estado { get; private set; }
        public bool SemFlag { get; private set; }
        public DateTime? DecididaEm { get; private set; }
        public string? DecididaPorSub { get; private set; }
        public string? DecididaPorNome { get; private set; }
        public bool Autoaprovacao { get; private set; }
        public string? MotivoAutoaprovacao { get; private set; }
        public DateTime? LiberadaEm { get; private set; }

        // E7b: publicação (Fatia ficou aguardando), marca de Liberar depois e dados da exclusão (preenchidos juntos, uma vez).
        public DateTime CriadaEm { get; private set; }
        public bool LiberadaDepois { get; private set; }
        public DateTime? ExcluidaEm { get; private set; }
        public string? ExcluidaPorSub { get; private set; }
        public string? ExcluidaPorNome { get; private set; }
        public string? MotivoExclusao { get; private set; }

        // E8b: número da issue "Limpeza da Fatia <código>" da exclusão (nulo = exclusão anterior à E8b ou o GitLab falhou).
        public long? IssueDeLimpezaNumero { get; private set; }

        // Gravado uma vez, só depois de excluída; repetir o mesmo número é idempotente.
        public Result RegistrarIssueDeLimpeza(long numero)
        {
            if (Estado != EstadoLiberacao.Excluida)
                return Result.Falha(new Erro("exclusao.nao-encontrada", $"A Fatia {CodigoFatia} não foi excluída.", TipoErro.NotFound));

            if (IssueDeLimpezaNumero is null)
            {
                IssueDeLimpezaNumero = numero;
                return Result.Sucesso();
            }

            return IssueDeLimpezaNumero == numero
                ? Result.Sucesso()
                : Result.Falha(new Erro("exclusao.issue-ja-registrada", $"A Fatia {CodigoFatia} já tem a issue de limpeza #{IssueDeLimpezaNumero}.", TipoErro.Conflict));
        }

        // A decisão da Liberação: só a Fatia com flag e aguardando vai a liberando (a pipeline aplica o flag no cluster).
        public bool PodeSerDecidida => !SemFlag && Estado == EstadoLiberacao.Aguardando;

        public Result Decidir(string sub, string nome, DateTime em, bool autoaprovacao = false, string? motivoAutoaprovacao = null)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            if (!PodeSerDecidida)
                return Result.Falha(new Erro("liberacao.fatia-invalida",
                    $"A Fatia {CodigoFatia} não está aguardando liberação ou não tem flag.", TipoErro.Failure));

            Estado = EstadoLiberacao.Liberando;
            DecididaEm = em;
            DecididaPorSub = sub;
            DecididaPorNome = nome;
            Autoaprovacao = autoaprovacao;
            MotivoAutoaprovacao = autoaprovacao ? motivoAutoaprovacao : null;
            return Result.Sucesso();
        }

        // E7b: Liberar depois (sem smoke nem ZAP). Mesmas marcas de decisão de Decidir, mais LiberadaDepois=true.
        public Result LiberarDepois(string sub, string nome, DateTime em, bool autoaprovacao = false, string? motivoAutoaprovacao = null)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            var pode = PodeLiberarDepois();
            if (!pode.IsSuccess)
                return pode;

            Estado = EstadoLiberacao.Liberando;
            LiberadaDepois = true;
            DecididaEm = em;
            DecididaPorSub = sub;
            DecididaPorNome = nome;
            Autoaprovacao = autoaprovacao;
            MotivoAutoaprovacao = autoaprovacao ? motivoAutoaprovacao : null;
            return Result.Sucesso();
        }

        // Confere sem gravar: aguardando e com flag (sem flag: 422; fora de aguardando, inclusive excluída: 409).
        public Result PodeLiberarDepois()
        {
            if (SemFlag)
                return Result.Falha(new Erro("liberacao.fatia-invalida", $"A Fatia {CodigoFatia} não tem flag.", TipoErro.Failure));
            if (Estado is not (EstadoLiberacao.Aguardando or EstadoLiberacao.LiberadaEmParte))
                return Result.Falha(new Erro("liberacao.fatia-nao-aguarda", $"A Fatia {CodigoFatia} não está aguardando liberação.", TipoErro.Conflict));

            return Result.Sucesso();
        }

        // E7b: Excluir vale só para Fatia aguardando com flag (mesmos erros de LiberarDepois). Liberada em parte não exclui: a API está ligada.
        public Result PodeExcluir()
            => Estado == EstadoLiberacao.LiberadaEmParte
                ? Result.Falha(new Erro("liberacao.fatia-nao-aguarda", $"A Fatia {CodigoFatia} está ligada na API: desligue antes de excluir.", TipoErro.Conflict))
                : PodeLiberarDepois();

        public Result Excluir(string sub, string nome, string motivo, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            var pode = PodeExcluir();
            if (!pode.IsSuccess)
                return pode;

            var texto = motivo?.Trim();
            if (string.IsNullOrEmpty(texto) || texto.Length < 10 || texto.Length > 2000)
                return Result.Falha(new Erro("exclusao.motivo-invalido", "O motivo da exclusão deve ter de 10 a 2000 caracteres.", TipoErro.Validation));

            Estado = EstadoLiberacao.Excluida;
            ExcluidaEm = em;
            ExcluidaPorSub = sub;
            ExcluidaPorNome = nome;
            MotivoExclusao = texto;
            return Result.Sucesso();
        }

        // O flag foi aplicado (ou nunca precisou de pipeline): liberando -> liberada. Repetir é idempotente (reentrega do webhook).
        // emParte (ADR-0029): algum Projeto que leva a Fatia ficou com o flag desligado.
        public Result MarcarLiberada(DateTime em, bool emParte = false)
        {
            if (Estado is EstadoLiberacao.Liberada or EstadoLiberacao.LiberadaEmParte)
                return Result.Sucesso();
            if (Estado != EstadoLiberacao.Liberando)
                return Result.Falha(new Erro("liberacao.transicao-invalida", $"A Liberação da Fatia {CodigoFatia} não pode ir de {Estado} para liberada.", TipoErro.Conflict));

            Estado = emParte ? EstadoLiberacao.LiberadaEmParte : EstadoLiberacao.Liberada;
            LiberadaEm = em;
            return Result.Sucesso();
        }

        // A pipeline falhou: liberando -> falha-ao-liberar. O banco guarda a intenção; nada se desfaz sozinho. Repetir é idempotente.
        public Result MarcarFalhaAoLiberar()
        {
            if (Estado == EstadoLiberacao.FalhaAoLiberar)
                return Result.Sucesso();
            if (Estado != EstadoLiberacao.Liberando)
                return Result.Falha(new Erro("liberacao.transicao-invalida", $"A Liberação da Fatia {CodigoFatia} não pode ir de {Estado} para falha-ao-liberar.", TipoErro.Conflict));

            Estado = EstadoLiberacao.FalhaAoLiberar;
            return Result.Sucesso();
        }

        // E7.4: Desligar o flag da Fatia: liberada ou falha-ao-liberar volta a aguardando (a decisão fica de histórico).
        // restaLigado (ADR-0029): desligou só o front e a API segue ligada.
        public Result Desligar(bool restaLigado = false)
        {
            var pode = PodeDesligar();
            if (!pode.IsSuccess)
                return pode;

            Estado = restaLigado ? EstadoLiberacao.LiberadaEmParte : EstadoLiberacao.Aguardando;
            return Result.Sucesso();
        }

        // Confere sem gravar se o flag pode ser desligado agora (liberada ou falha-ao-liberar, com flag).
        public Result PodeDesligar()
        {
            if (Estado == EstadoLiberacao.Liberando)
                return Result.Falha(new Erro("flag.em-aplicacao", "O flag está sendo aplicado; aguarde a pipeline terminar.", TipoErro.Conflict));
            if (SemFlag || Estado is not (EstadoLiberacao.Liberada or EstadoLiberacao.LiberadaEmParte or EstadoLiberacao.FalhaAoLiberar))
                return Result.Falha(new Erro("flag.nao-esta-ligada", $"O flag da Fatia {CodigoFatia} não está ligado.", TipoErro.Conflict));

            return Result.Sucesso();
        }

        // E6: o Fluxo da Fatia foi revertido; liberada, liberando ou falha-ao-liberar voltam a aguardando (flag desligado, ADR-0025). A decisão fica de histórico.
        public Result VoltarPorRollback()
        {
            if (!SemFlag)
                Estado = EstadoLiberacao.Aguardando;
            return Result.Sucesso();
        }

        // Reexecutar: falha-ao-liberar -> liberando (nova Ação Liberar).
        // E6.2 (desvincular): a Liberação da Fatia do Fluxo desvinculado segue a Entrega nova.
        public void PassarParaEntrega(long entregaId) => EntregaId = entregaId;

        public Result Reexecutar()
        {
            if (Estado != EstadoLiberacao.FalhaAoLiberar)
                return Result.Falha(new Erro("liberacao.reexecucao-invalida", $"A Fatia {CodigoFatia} não está com falha ao liberar; só se reexecuta a que falhou.", TipoErro.Conflict));

            Estado = EstadoLiberacao.Liberando;
            return Result.Sucesso();
        }

        public static LiberacaoDaFatiaEntity Criar(long aplicacaoId, long entregaId, string codigoFatia, bool semFlag, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(codigoFatia, nameof(codigoFatia));

            return new LiberacaoDaFatiaEntity
            {
                AplicacaoId = aplicacaoId,
                EntregaId = entregaId,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                SemFlag = semFlag,
                Estado = semFlag ? EstadoLiberacao.Liberada : EstadoLiberacao.Aguardando,
                LiberadaEm = semFlag ? em : null,
                CriadaEm = em
            };
        }
    }
}
