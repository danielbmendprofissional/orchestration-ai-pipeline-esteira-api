using System.Text.RegularExpressions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    public sealed partial class FluxoEntity : EntityBase
    {
        private readonly List<FluxoFatiaEntity> _fatias = [];
        private readonly List<EtapaFluxoEntity> _etapas = [];

        private FluxoEntity() { }

        public long EntregaId { get; private set; }
        public long ProjetoId { get; private set; }
        public TipoMudanca TipoMudanca { get; private set; }
        // Nulo até o Artefato chegar (o `esteira-abrir` do `fluxo` registra o primeiro).
        public string? Sha { get; private set; }
        // E4b: `X.Y.Z`, gravada uma vez na reserva da produção; nunca muda nem volta a nulo.
        public string? Versao { get; private set; }
        // E4b: rótulo (imagem :X.Y.Z e tag git, job `rotulo`). RotuloFalhouEm volta a nulo ao Reaplicar; TentativasDeRotulo compõe a chave da Ação.
        public DateTime? RotuladoEm { get; private set; }
        public DateTime? RotuloFalhouEm { get; private set; }
        public int TentativasDeRotulo { get; private set; }
        // E5: preenchido quando a primeira geração completa das Notas de entrega termina; nulo = pendente (se a Etapa hml já começou).
        public DateTime? NotasGeradasEm { get; private set; }
        public IReadOnlyList<FluxoFatiaEntity> Fatias => _fatias;
        // Abertura, QA, HML e PRD (E1b): criadas com o Fluxo.
        public IReadOnlyList<EtapaFluxoEntity> Etapas => _etapas;

        // E4: preenchidos quando o Fluxo é Superado; nunca voltam.
        public DateTime? SuperadoEm { get; private set; }
        public long? SuperadoPorFluxoId { get; private set; }
        public bool Superado => SuperadoEm is not null;

        // E5: idempotente (mantém a primeira data).
        public Result MarcarNotasGeradas(DateTime em)
        {
            NotasGeradasEm ??= em;
            return Result.Sucesso();
        }

        // E4b: grava o número uma vez só (a reserva da produção). Superado nunca reserva: não recebe número.
        public Result AtribuirVersao(VersaoPublicada versao)
        {
            Guard.AgainstNull(versao, nameof(versao));

            if (Versao is not null)
                return Result.Falha(new Erro("fluxo.versao-ja-atribuida", "O Fluxo já tem versão; ela não muda.", TipoErro.Conflict));
            if (Superado)
                return Result.Falha(new Erro("fluxo.superado", "Fluxo Superado não recebe versão.", TipoErro.Conflict));

            Versao = versao.ToString();
            return Result.Sucesso();
        }

        // E4b: minor <-> major enquanto a prd não foi confirmada e não há número. Mesmo tipo: sucesso sem mudança.
        public bool TipoTravado => Superado || Cancelado || Versao is not null || Etapa(EtapaDoFluxo.Prd).ConfirmadaEm is not null
            || TipoMudanca == TipoMudanca.Patch;

        public Result AlterarTipoDaMudanca(TipoMudanca tipo)
        {
            Guard.AgainstInvalidEnum<TipoMudanca>(tipo, nameof(tipo));
            if (tipo == TipoMudanca.Patch && TipoMudanca != TipoMudanca.Patch)
                return Result.Falha(new Erro("fluxo.tipo-invalido", "O tipo da mudança deve ser minor ou major.", TipoErro.Validation));

            if (TipoTravado)
                return Result.Falha(new Erro("fluxo.tipo-travado", "O tipo da mudança não pode mais ser alterado.", TipoErro.Conflict));

            TipoMudanca = tipo;
            return Result.Sucesso();
        }

        // E4b: webhook do `rotulo` em success. Idempotente (mantém a primeira data) e limpa a falha.
        public Result RegistrarRotuloAplicado(DateTime em)
        {
            RotuladoEm ??= em;
            RotuloFalhouEm = null;
            return Result.Sucesso();
        }

        // E4b: webhook do `rotulo` em failed/canceled. Já rotulado ignora; falha repetida mantém a primeira data.
        public Result RegistrarRotuloFalhou(DateTime em)
        {
            if (RotuladoEm is null)
                RotuloFalhouEm ??= em;
            return Result.Sucesso();
        }

        // E4b: Reaplicar só com o rótulo falho (como EstadoDoRotulo: RotuloFalhouEm, ou a Ação `rotular` da tentativa atual em `falhou`,
        // que o chamador informa em `acaoFalhou`). Sobe a tentativa (compõe a chave da Ação nova) e zera a falha.
        public Result PrepararReaplicacaoDoRotulo(bool acaoFalhou = false)
        {
            if (Versao is null || RotuladoEm is not null || (RotuloFalhouEm is null && !acaoFalhou))
                return Result.Falha(new Erro("rotulo.reaplicacao-invalida", "Só um rótulo que falhou pode ser reaplicado.", TipoErro.Conflict));

            TentativasDeRotulo++;
            RotuloFalhouEm = null;
            return Result.Sucesso();
        }

        public EtapaFluxoEntity Etapa(EtapaDoFluxo etapa) => _etapas.Single(e => e.Etapa == etapa);

        // E4: marca o Fluxo como Superado por outro. Já Superado: idempotente, mantém os dados originais.
        public Result Superar(long porFluxoId, DateTime em)
        {
            if (porFluxoId == Id)
                return Result.Falha(new Erro("fluxo.superado-por-si", "O Fluxo não pode ser Superado por ele mesmo.", TipoErro.Validation));

            if (Superado)
                return Result.Sucesso();

            SuperadoEm = em;
            SuperadoPorFluxoId = porFluxoId;
            // Escreve cada Etapa (token de concorrência): aprovar/confirmar/Atalho/Reexecutar da mesma Etapa, lidos antes do Superado,
            // perdem a corrida em vez de deixar um Fluxo Superado com decisão ou ocupação nova.
            foreach (var etapa in _etapas)
                etapa.RegistrarSuperacao(em);
            return Result.Sucesso();
        }

        // E4: no qa, o Fluxo mais velho do mesmo Projeto, ainda vivo e com o qa não aprovado (concluido/pulada seguem), é Superado.
        public bool ElegivelParaSuperarNoQa(FluxoEntity novo)
        {
            if (!Operavel || novo.ProjetoId != ProjetoId || Id >= novo.Id)
                return false;

            return Etapa(EtapaDoFluxo.Qa).Estado is not (EstadoEtapa.Concluido or EstadoEtapa.Pulada);
        }

        // E4 (ADR-0021): quando a ocupação do Ambiente é liberada. O Fluxo Revertido (E6) é terminal e também libera. falhou e bloqueada mantêm. `reservouProducao`: o Fluxo acabou de
        // reservar a produção (o hml sai junto). qa não tem ocupação.
        public bool DeveLiberarOcupacao(AmbienteDeploy ambiente, bool reservouProducao)
        {
            Guard.AgainstInvalidEnum<AmbienteDeploy>(ambiente, nameof(ambiente));

            return ambiente switch
            {
                AmbienteDeploy.Hml => Superado || Cancelado || Revertido || reservouProducao
                    || Etapa(EtapaDoFluxo.Hml).Estado is EstadoEtapa.Reprovada or EstadoEtapa.Pulada,
                AmbienteDeploy.Producao => Superado || Cancelado || Revertido || Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido,
                _ => false
            };
        }

        internal static Result<FluxoEntity> Criar(long projetoId, TipoMudanca tipo, IReadOnlyList<FatiaDaEntrega> fatias, DateTime abertaEm)
        {
            Guard.AgainstInvalidEnum<TipoMudanca>(tipo, nameof(tipo));

            var fluxo = new FluxoEntity { ProjetoId = projetoId, TipoMudanca = tipo };
            foreach (var fatia in fatias)
            {
                var codigo = (fatia.Codigo ?? string.Empty).Trim().ToUpperInvariant();
                if (codigo.Length == 0)
                    return new Erro("entrega.fatia-invalida", "Informe o código da Fatia.", TipoErro.Validation);
                if (fluxo._fatias.Any(f => f.CodigoFatia == codigo))
                    return new Erro("entrega.fatia-duplicada", $"A Fatia {codigo} aparece mais de uma vez no mesmo Projeto.", TipoErro.Validation);

                fluxo._fatias.Add(new FluxoFatiaEntity(codigo, fatia.ComFlag, fatia.ComContract));
            }

            fluxo._etapas.Add(new EtapaFluxoEntity(EtapaDoFluxo.Abertura, EstadoEtapa.Concluido, abertaEm));
            foreach (var etapa in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml, EtapaDoFluxo.Prd })
                fluxo._etapas.Add(new EtapaFluxoEntity(etapa, EstadoEtapa.NaoIniciado, abertaEm));

            return Result<FluxoEntity>.Sucesso(fluxo);
        }

        // O primeiro SHA registra; o mesmo SHA de novo é idempotente; outro SHA é recusado (o Artefato do Fluxo é um só).
        public Result RegistrarSha(string sha)
        {
            if (sha is null || !ShaValido().IsMatch(sha))
                return Result.Falha(new Erro("pipeline.sha-invalido", "O SHA precisa ter 40 caracteres hexadecimais minúsculos.", TipoErro.Validation));

            if (Sha is null)
            {
                Sha = sha;
                return Result.Sucesso();
            }

            return Sha == sha
                ? Result.Sucesso()
                : Result.Falha(new Erro("pipeline.sha-diferente", "O Fluxo já tem outro SHA registrado.", TipoErro.Conflict));
        }

        // E3: qa e hml concluido/pulada levam a prd de nao-iniciado a aguardando-aprovacao (a vez do Publicador). Idempotente.
        public Result AplicarAprovacao(DateTime em)
        {
            static bool Decidida(EtapaFluxoEntity e) => e.Estado is EstadoEtapa.Concluido or EstadoEtapa.Pulada;

            if (!Decidida(Etapa(EtapaDoFluxo.Qa)) || !Decidida(Etapa(EtapaDoFluxo.Hml)))
                return Result.Sucesso();

            var prd = Etapa(EtapaDoFluxo.Prd);
            return prd.Estado == EstadoEtapa.NaoIniciado ? prd.AguardarAprovacao(em) : Result.Sucesso();
        }

        // feature_flags do Ambiente (spec E1): qa/hml ligam e produção desliga cada Fatia com flag; Fatia sem flag não aparece.
        // Ordem ordinal pelo código, para a resposta ser estável.
        public string FeatureFlags(AmbienteDeploy ambiente)
        {
            Guard.AgainstInvalidEnum<AmbienteDeploy>(ambiente, nameof(ambiente));

            var valor = ambiente == AmbienteDeploy.Producao ? "false" : "true";
            return string.Join(',', _fatias.Where(f => f.ComFlag)
                .Select(f => f.CodigoFatia).OrderBy(c => c, StringComparer.Ordinal).Select(c => $"{c}={valor}"));
        }

        // E7: com o estado do banco, produção devolve o estado completo do Projeto (toda linha, true ou false) e as Fatias com flag deste Fluxo
        // sem linha como false, para um deploy novo nunca desligar Fatia já liberada. qa e hml seguem derivados do Fluxo.
        public string FeatureFlags(AmbienteDeploy ambiente, IEnumerable<FlagDeProducao> doBanco)
        {
            Guard.AgainstNull(doBanco, nameof(doBanco));
            if (ambiente != AmbienteDeploy.Producao)
                return FeatureFlags(ambiente);

            var valores = _fatias.Where(f => f.ComFlag).ToDictionary(f => f.CodigoFatia, _ => false, StringComparer.Ordinal);
            foreach (var linha in doBanco)
                valores[linha.CodigoFatia] = linha.Ligado;

            return string.Join(',', valores.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={(v.Value ? "true" : "false")}"));
        }

        [GeneratedRegex("^[0-9a-f]{40}$")]
        private static partial Regex ShaValido();
    }

    public sealed class FluxoFatiaEntity : EntityBase
    {
        private FluxoFatiaEntity() { }

        internal FluxoFatiaEntity(string codigoFatia, bool comFlag, bool comContract = false)
        {
            CodigoFatia = codigoFatia;
            ComFlag = comFlag;
            ComContract = comContract;
        }

        public long FluxoId { get; private set; }
        // Em maiúsculo, como no mapa (B2).
        public string CodigoFatia { get; private set; } = default!;
        // Espelha `flag: sim|não` da spec no momento da abertura.
        public bool ComFlag { get; private set; }
        // E6: espelha `contract: sim|não` da spec da Fatia na abertura (a Fatia roda migração `contract`); ausente = false.
        public bool ComContract { get; private set; }
    }
}
