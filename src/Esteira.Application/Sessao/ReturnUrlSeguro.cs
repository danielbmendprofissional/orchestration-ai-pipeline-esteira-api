namespace Esteira.Application.Sessao
{
    // O retorno do login é só um caminho relativo da mesma origem ("/algo"). Qualquer outra forma
    // (host externo, esquema, "//", "/\", caractere de controle) vira "/": nunca redireciona para fora.
    public static class ReturnUrlSeguro
    {
        public const string Raiz = "/";
        public const int TamanhoMaximo = 512;

        public static string Normalizar(string? returnUrl)
        {
            if (string.IsNullOrWhiteSpace(returnUrl) || returnUrl.Length > TamanhoMaximo || !Seguro(returnUrl))
                return Raiz;

            // O navegador/proxy pode decodificar de novo: as mesmas regras valem a cada forma decodificada.
            var atual = returnUrl;

            for (var rodada = 0; rodada < 3; rodada++)
            {
                if (!TentarDecodificar(atual, out var decodificado))
                    return Raiz;

                if (decodificado == atual)
                    break;

                if (!Seguro(decodificado))
                    return Raiz;

                atual = decodificado;
            }

            return returnUrl;
        }

        private static bool Seguro(string valor)
        {
            if (valor.Length == 0 || valor[0] != '/')
                return false;

            if (valor.Length > 1 && (valor[1] == '/' || valor[1] == (char)92))
                return false;

            return !valor.Any(char.IsControl);
        }

        // Falso quando há "%" sem dois dígitos hexadecimais depois, ou bytes que não formam UTF-8 válido.
        private static bool TentarDecodificar(string valor, out string decodificado)
        {
            decodificado = valor;

            if (!valor.Contains('%'))
                return true;

            var utf8 = new System.Text.UTF8Encoding(false, true);
            var bytes = new List<byte>(valor.Length);

            try
            {
                var origem = utf8.GetBytes(valor);

                for (var i = 0; i < origem.Length; i++)
                {
                    if (origem[i] != (byte)37)
                    {
                        bytes.Add(origem[i]);
                        continue;
                    }

                    if (i + 2 >= origem.Length || !Uri.IsHexDigit((char)origem[i + 1]) || !Uri.IsHexDigit((char)origem[i + 2]))
                        return false;

                    bytes.Add(Convert.ToByte(new string([(char)origem[i + 1], (char)origem[i + 2]]), 16));
                    i += 2;
                }

                decodificado = utf8.GetString(bytes.ToArray());
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }
}
