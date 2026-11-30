/*
This file is part of a modified version of DS4Windows.

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;

namespace DS4Windows.Licensing
{
    /// <summary>
    /// Configuração fixa do sistema de licenças.
    /// </summary>
    public static class LicenseConfig
    {
        // Servidor de licenças publicado no Railway (repositório license-server).
        private const string ProductionServerUrl = "https://license-server.up.railway.app";

        // Chave pública ECDSA P-256 (SPKI DER, base64) que corresponde à LICENSE_PRIVATE_KEY do
        // servidor (license-server/public-key.txt). Se a chave do servidor for trocada, troque aqui também.
        public const string PublicKeySpkiBase64 =
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEbmLpma16JxsJd5UrIsirYRNwAwnHA+e1C/uWPPfgH/ZwXMaaDPUz14ig5KyAKRmMGAgvgwWqTNVsRLMwAdGpjw==";

        /// <summary>Tempo máximo de cada chamada ao servidor.</summary>
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Tolerância para relógio atrasado durante o teste: se a hora do PC voltar mais que isto em relação
        /// à última vez que o app rodou, o teste só volta a valer depois de confirmar com o servidor.
        /// </summary>
        public static readonly TimeSpan ClockRollbackTolerance = TimeSpan.FromHours(2);

        public static string ServerUrl
        {
            get
            {
#if DEBUG
                // Em builds Debug dá para apontar para outro servidor (ex.: http://localhost:3000).
                string overrideUrl = Environment.GetEnvironmentVariable("DS4W_LICENSE_SERVER");
                if (!string.IsNullOrWhiteSpace(overrideUrl))
                {
                    return overrideUrl.Trim().TrimEnd('/');
                }
#endif
                return ProductionServerUrl;
            }
        }
    }
}
