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
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DS4Windows.Licensing
{
    /// <summary>
    /// Gera o Machine ID do PC: 16 caracteres base32 (Crockford) em 4 grupos, ex.: 7KQ2-M9XD-4TRA-PC8C.
    ///
    /// Fontes (todas lidas do registro, sem WMI, para o resultado ser sempre o mesmo):
    ///   - MachineGuid do Windows (muda ao reinstalar o Windows)
    ///   - fabricante e modelo da placa-mãe (BIOS/SMBIOS)
    /// Só um hash é exibido/enviado; os valores originais nunca saem do PC.
    /// </summary>
    public static class MachineId
    {
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        private const string Salt = "ds4w-mid-v1";

        private static string cached;

        public static string Get()
        {
            return cached ??= Compute();
        }

        private static string Compute()
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

            string machineGuid;
            using (RegistryKey crypto = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
            {
                machineGuid = (crypto?.GetValue("MachineGuid") as string)?.Trim().ToLowerInvariant();
            }

            if (string.IsNullOrEmpty(machineGuid))
            {
                throw new InvalidOperationException("Não foi possível ler o identificador do Windows (MachineGuid).");
            }

            string boardMaker = string.Empty;
            string boardModel = string.Empty;
            using (RegistryKey bios = hklm.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
            {
                boardMaker = (bios?.GetValue("BaseBoardManufacturer") as string)?.Trim() ?? string.Empty;
                boardModel = (bios?.GetValue("BaseBoardProduct") as string)?.Trim() ?? string.Empty;
            }

            string material = $"{Salt}|{machineGuid}|{boardMaker}|{boardModel}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            string encoded = EncodeBase32(hash, 10); // 80 bits -> 16 caracteres

            return $"{encoded[..4]}-{encoded.Substring(4, 4)}-{encoded.Substring(8, 4)}-{encoded.Substring(12, 4)}";
        }

        private static string EncodeBase32(byte[] data, int byteCount)
        {
            var sb = new StringBuilder((byteCount * 8 + 4) / 5);
            int buffer = 0;
            int bits = 0;
            for (int i = 0; i < byteCount; i++)
            {
                buffer = (buffer << 8) | data[i];
                bits += 8;
                while (bits >= 5)
                {
                    sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                    bits -= 5;
                }
            }

            if (bits > 0)
            {
                sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
            }

            return sb.ToString();
        }
    }
}
