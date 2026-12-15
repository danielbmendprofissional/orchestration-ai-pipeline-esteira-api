namespace Esteira.Domain.Entregas
{
    // Exposto em kebab-case. Os demais estados da ADR-0023 entram com E3, E4, E6 e E7.
    // E7: PublicadaAguardandoLiberacao e Concluida só existem com a Liberação ligada (EntregaEntity.EstadoComLiberacao).
    public enum EstadoEntrega { BloqueadaOuFalha, AguardandoAprovacao, EmAndamento, Superada, PublicadaAguardandoLiberacao, Concluida }

    public enum VezDe { AprovadorTecnico, Publicador, AprovadorDeNegocio }

    // E7: o que a Liberação acrescenta ao estado da Entrega. `Selecionadas` são os estados das Fatias escolhidas na decisão.
    public sealed record LiberacaoDaEntrega(DateTime? DecididaEm, IReadOnlyCollection<EstadoLiberacao> Selecionadas);

    // E4: estado do Fluxo. superado e em-fila entram acima do que as Etapas já derivam. Calculado, nunca gravado.
    public enum EstadoFluxo { Superado, EmFila, BloqueadaOuFalha, AguardandoAprovacao, EmAndamento }

    public sealed record EstadoDoFluxo(EstadoFluxo Estado, VezDe? VezDe)
    {
        public static EstadoDoFluxo Calcular(FluxoEntity fluxo, bool emFila)
        {
            if (fluxo.Superado)
                return new EstadoDoFluxo(EstadoFluxo.Superado, null);
            if (emFila)
                return new EstadoDoFluxo(EstadoFluxo.EmFila, null);

            var etapas = EstadoDaEntrega.Calcular(fluxo.Etapas);
            var estado = etapas.Estado switch
            {
                EstadoEntrega.BloqueadaOuFalha => EstadoFluxo.BloqueadaOuFalha,
                EstadoEntrega.AguardandoAprovacao => EstadoFluxo.AguardandoAprovacao,
                _ => EstadoFluxo.EmAndamento
            };
            return new EstadoDoFluxo(estado, etapas.VezDe);
        }
    }

    // Estado da Entrega (ADR-0023): o primeiro que valer, na ordem da ADR. Calculado, nunca gravado.
    public sealed record EstadoDaEntrega(EstadoEntrega Estado, VezDe? VezDe)
    {
        // E4: Superada quando todos os Fluxos estão Superados; senão, só os Fluxos vivos contam.
        public static EstadoDaEntrega Calcular(IReadOnlyCollection<FluxoEntity> fluxos)
        {
            if (fluxos.Count > 0 && fluxos.All(f => f.Superado))
                return new EstadoDaEntrega(EstadoEntrega.Superada, null);

            return Calcular(fluxos.Where(f => !f.Superado).SelectMany(f => f.Etapas));
        }

        // E7 (spec 09, "Dados"): com todos os Fluxos vivos com a prd concluida, a vez é do Aprovador de negócio até a Liberação ser decidida;
        // decidida, a Entrega conclui quando nenhuma Fatia selecionada está liberando ou falhou. Antes disso vale o estado das Etapas.
        public static EstadoDaEntrega Calcular(IReadOnlyCollection<FluxoEntity> fluxos, LiberacaoDaEntrega liberacao)
        {
            var estado = Calcular(fluxos);
            if (estado.Estado != EstadoEntrega.EmAndamento)
                return estado;

            var vivos = fluxos.Where(f => !f.Superado).ToList();
            if (vivos.Count == 0 || vivos.Any(f => f.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido))
                return estado;

            if (liberacao.DecididaEm is null)
                return new EstadoDaEntrega(EstadoEntrega.PublicadaAguardandoLiberacao, Entregas.VezDe.AprovadorDeNegocio);
            if (liberacao.Selecionadas.Contains(EstadoLiberacao.FalhaAoLiberar))
                return new EstadoDaEntrega(EstadoEntrega.BloqueadaOuFalha, null);
            if (liberacao.Selecionadas.Contains(EstadoLiberacao.Liberando))
                return new EstadoDaEntrega(EstadoEntrega.EmAndamento, null);
            return new EstadoDaEntrega(EstadoEntrega.Concluida, null);
        }

        public static EstadoDaEntrega Calcular(IEnumerable<EtapaFluxoEntity> etapas)
        {
            var lista = etapas.ToList();

            if (lista.Any(e => e.Estado is EstadoEtapa.Falhou or EstadoEtapa.Bloqueada or EstadoEtapa.Reprovada))
                return new EstadoDaEntrega(EstadoEntrega.BloqueadaOuFalha, null);

            // prd esperando o Publicador (confirmada e ainda aguardando o bot = em andamento).
            if (lista.Any(e => e.Etapa == EtapaDoFluxo.Prd && e.Estado == EstadoEtapa.AguardandoAprovacao && e.ConfirmadaEm is null))
                return new EstadoDaEntrega(EstadoEntrega.AguardandoAprovacao, Entregas.VezDe.Publicador);

            // qa e hml esperam o aprovador técnico.
            if (lista.Any(e => e.Etapa != EtapaDoFluxo.Prd && e.Estado == EstadoEtapa.AguardandoAprovacao))
                return new EstadoDaEntrega(EstadoEntrega.AguardandoAprovacao, Entregas.VezDe.AprovadorTecnico);

            return new EstadoDaEntrega(EstadoEntrega.EmAndamento, null);
        }
    }
}
