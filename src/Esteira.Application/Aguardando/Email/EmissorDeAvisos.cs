using Microsoft.Extensions.Logging;

namespace Esteira.Application.Aguardando.Email
{
    // Uma passada do aviso por e-mail (E3b, critérios 11 a 16 e 20): para cada pessoa com papel, as Decisões da caixa dela (a mesma montagem da
    // tela, sem duplicar a regra) que ainda não têm envio gravado. A linha única é gravada ANTES de enviar: quem perde a corrida (duas passadas,
    // duas réplicas) não envia. O e-mail só avisa; não carrega botão nem token (ver MontadorDeEmail).
    public sealed class EmissorDeAvisos(
        MontadorDaCaixa montador, IPessoasParaAvisoQuery pessoas, IEnvioDeAvisoRepositorio envios, IEnviadorDeEmail enviador,
        IOpcoesDoAviso opcoes, TimeProvider relogio, ILogger<EmissorDeAvisos> log)
    {
        public const string CodigoSmtpNaoConfigurado = "email.smtp-nao-configurado";
        private const string SecaoDecisoes = "decisoes";

        public async Task<ResumoDaPassada> ExecutarAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(opcoes.UrlPublica))
            {
                log.LogWarning("Aviso por e-mail parado: Esteira:UrlPublica não está configurada.");
                return new ResumoDaPassada(0, 0, 0, false);
            }

            int enviados = 0, semEmail = 0, falhas = 0;
            foreach (var pessoa in await pessoas.ListarAsync(cancellationToken))
            {
                try
                {
                    var itens = (await montador.MontarAsync(pessoa.Sub, false, null, cancellationToken)).Where(i => i.Secao == SecaoDecisoes);
                    foreach (var item in itens)
                    {
                        switch (await AvisarAsync(pessoa, item, cancellationToken))
                        {
                            case Desfecho.Enviado: enviados++; break;
                            case Desfecho.SemEmail: semEmail++; break;
                            case Desfecho.Falhou: falhas++; break;
                            case Desfecho.SmtpNaoConfigurado:
                                // Uma vez por passada: o motivo vai ao log e a passada para (nada foi gravado, a próxima tenta de novo).
                                log.LogWarning("Aviso por e-mail parado nesta passada: {Motivo} ({Codigo}).", "envio de e-mail não configurado", CodigoSmtpNaoConfigurado);
                                return new ResumoDaPassada(enviados, semEmail, falhas, true);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("O aviso de uma pessoa falhou ({Tipo}); segue com as outras.", ex.GetType().Name);
                }
            }

            if (enviados + semEmail + falhas > 0)
                log.LogInformation("Aviso por e-mail: {Enviados} enviado(s), {SemEmail} sem e-mail, {Falhas} falha(s).", enviados, semEmail, falhas);
            return new ResumoDaPassada(enviados, semEmail, falhas, false);
        }

        private enum Desfecho { Nada, Enviado, SemEmail, Falhou, SmtpNaoConfigurado }

        private async Task<Desfecho> AvisarAsync(PessoaParaAviso pessoa, ItemDaCaixaDto item, CancellationToken ct)
        {
            var temEmail = !string.IsNullOrWhiteSpace(pessoa.Email);
            var agora = relogio.GetUtcNow().UtcDateTime;
            var existente = await envios.ObterAsync(pessoa.Sub, item.Id, ct);

            if (existente is null)
            {
                if (!temEmail)
                {
                    if (!await envios.ReservarAsync(pessoa.Sub, item.Id, item.Tipo, item.Aplicacao.Id, ResultadoDoEnvio.SemEmail, agora, ct))
                        return Desfecho.Nada;
                    log.LogInformation("Sem e-mail conhecido para avisar a Decisão {Item}; segue só na caixa.", item.Id);
                    return Desfecho.SemEmail;
                }

                if (!await envios.ReservarAsync(pessoa.Sub, item.Id, item.Tipo, item.Aplicacao.Id, ResultadoDoEnvio.Falhou, agora, ct))
                    return Desfecho.Nada;
            }
            else if (existente.Resultado == ResultadoDoEnvio.Falhou && existente.Tentativas < opcoes.Tentativas && temEmail)
            {
                if (!await envios.ReservarNovaTentativaAsync(pessoa.Sub, item.Id, existente.Tentativas, agora, ct))
                    return Desfecho.Nada;
            }
            else
            {
                return Desfecho.Nada;
            }

            var email = MontadorDeEmail.Montar(
                new ItemParaEmail(item.Id, item.Titulo, item.Referencia, item.Contexto, item.Evidencias, item.Papel), opcoes.UrlPublica!);
            var r = await enviador.EnviarAsync(pessoa.Email!, email, ct);

            if (r.IsSuccess)
            {
                await envios.MarcarAsync(pessoa.Sub, item.Id, ResultadoDoEnvio.Enviado, relogio.GetUtcNow().UtcDateTime, ct);
                return Desfecho.Enviado;
            }

            if (r.Errors.Any(e => e.Code == CodigoSmtpNaoConfigurado))
            {
                // Não é falha do envio: não gasta tentativa. A reserva nova é apagada; a de nova tentativa devolve a que gastou.
                if (existente is null)
                    await envios.DesfazerAsync(pessoa.Sub, item.Id, ct);
                else
                    await envios.DevolverTentativaAsync(pessoa.Sub, item.Id, existente.Tentativas, ct);
                return Desfecho.SmtpNaoConfigurado;
            }

            log.LogWarning("Falha ao enviar o aviso da Decisão {Item} ({Codigo}); a linha fica como falhou.", item.Id, r.Errors.FirstOrDefault()?.Code);
            return Desfecho.Falhou;
        }
    }
}
