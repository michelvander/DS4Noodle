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
using System.Windows;
using System.Windows.Media;
using DS4Windows.Licensing;

namespace DS4WinWPF.DS4Forms
{
    /// <summary>
    /// Mostra o Machine ID, o status do teste/licença e permite ativar uma chave.
    /// Quem abre a janela decide o que fazer depois olhando LicenseManager.Instance.CanRun.
    /// </summary>
    public partial class ActivationWindow : Window
    {
        private readonly LicenseManager license = LicenseManager.Instance;
        private readonly bool blockingMode;
        private bool busy;
        // Chave que o servidor disse estar ativada em outro PC; permite oferecer a troca.
        private string pendingTransferKey;
        private readonly System.Threading.CancellationTokenSource closing = new();

        /// <param name="blockingMode">
        /// true na inicialização (ou quando a licença foi perdida): sem licença válida, fechar = sair do programa.
        /// </param>
        public ActivationWindow(bool blockingMode)
        {
            InitializeComponent();
            this.blockingMode = blockingMode;
            machineIdTxt.Text = license.MachineIdValue;
            license.StatusChanged += License_StatusChanged;
            Closed += (_, _) => { closing.Cancel(); license.StatusChanged -= License_StatusChanged; };
            Refresh();
        }

        private void License_StatusChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(Refresh);
        }

        private void Refresh()
        {
            bool licensed = license.Status == LicenseStatus.Licensed;
            activatePanel.Visibility = licensed ? Visibility.Collapsed : Visibility.Visible;
            licensedPanel.Visibility = licensed ? Visibility.Visible : Visibility.Collapsed;
            licensedKeyTxt.Text = license.LicenseKey ?? "Arquivo offline";
            continueTrialBtn.Visibility = license.Status == LicenseStatus.Trial ? Visibility.Visible : Visibility.Collapsed;
            retryTrialBtn.Content = license.Status == LicenseStatus.None ? "Iniciar teste" : "Atualizar teste";
            retryTrialBtn.Visibility = !licensed ? Visibility.Visible : Visibility.Collapsed;

            switch (license.Status)
            {
                case LicenseStatus.Licensed:
                    statusTitle.Text = "Licença ativa";
                    statusDetail.Text = "Este PC tem uma licença vitalícia. Obrigado pela compra!";
                    break;
                case LicenseStatus.Trial:
                    statusTitle.Text = $"Período de teste: {license.TrialTimeLeftText}";
                    statusDetail.Text = license.TrialExpiresUtc is DateTime exp
                        ? $"O teste termina em {exp.ToLocalTime():dd/MM/yyyy 'às' HH:mm}. Depois disso, é preciso ativar uma chave para continuar usando."
                        : string.Empty;
                    break;
                case LicenseStatus.TrialExpired:
                    statusTitle.Text = "O período de teste terminou";
                    statusDetail.Text = "Para continuar usando, ative uma chave de licença.";
                    break;
                default:
                    statusTitle.Text = "Ativação necessária";
                    statusDetail.Text = "Inicie o teste pela internet ou importe um arquivo offline. " +
                        "Se você já tem uma chave, ative-a abaixo.";
                    break;
            }

            if (!licensed && license.Notice != null) statusDetail.Text = license.Notice + " " + statusDetail.Text;
            if (license.CanRun)
            {
                closeBtn.Content = "Fechar";
            }
            else
            {
                closeBtn.Content = blockingMode ? "Sair do programa" : "Fechar";
            }

            // No modo teste o botão principal é "Continuar teste"; "Fechar" faz o mesmo e fica redundante.
            closeBtn.Visibility = license.Status == LicenseStatus.Trial && blockingMode
                ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowMessage(string text, bool error)
        {
            messageTxt.Text = text;
            messageTxt.Foreground = error
                ? new SolidColorBrush(Color.FromRgb(0xD9, 0x3B, 0x30))
                : new SolidColorBrush(Color.FromRgb(0x2E, 0x9E, 0x5B));
            messageTxt.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetBusy(bool value)
        {
            busy = value;
            importBtn.IsEnabled = !value;
            activateBtn.IsEnabled = !value;
            retryTrialBtn.IsEnabled = !value;
            keyTxt.IsEnabled = !value;
            transferBtn.IsEnabled = !value;
            Cursor = value ? System.Windows.Input.Cursors.Wait : null;
        }

        private void Import_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Licença DS4 Noodle|*.license" };
            if (dialog.ShowDialog(this) != true) return;
            var result = license.ImportFile(dialog.FileName);
            ShowMessage(result.Success ? "Arquivo ativado neste PC." : result.Message, !result.Success);
            Refresh();
        }

        private void Recover_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    LicenseConfig.ServerUrl + "/recuperar") { UseShellExecute = true });
            }
            catch (Exception) { ShowMessage("Acesse " + LicenseConfig.ServerUrl + "/recuperar", true); }
        }

        private void CopyIdBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(license.MachineIdValue);
                ShowMessage("Machine ID copiado.", false);
            }
            catch (Exception)
            {
                machineIdTxt.Focus();
                machineIdTxt.SelectAll();
                ShowMessage("Não foi possível copiar. Selecione o código e use Ctrl+C.", true);
            }
        }

        private async void ActivateBtn_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            SetBusy(true);
            ShowMessage("Ativando...", false);
            pendingTransferKey = null;
            mailCode.Clear();
            mailCode.Visibility = Visibility.Collapsed;
            transferBtn.Visibility = Visibility.Collapsed;
            try
            {
                string key = keyTxt.Text;
                LicenseResult result = await license.ActivateAsync(key, closing.Token);
                if (result.Success)
                {
                    ShowMessage("Licença ativada com sucesso!", false);
                    keyTxt.Clear();
                }
                else
                {
                    ShowMessage(result.Message, true);
                    if (result.ErrorCode == "machine_mismatch")
                    {
                        pendingTransferKey = key;
                        transferBtn.Visibility = Visibility.Visible;
                    }
                }
            }
            finally
            {
                SetBusy(false);
                Refresh();
            }
        }

        private async void TransferBtn_Click(object sender, RoutedEventArgs e)
        {
            if (busy || string.IsNullOrWhiteSpace(pendingTransferKey)) return;

            MessageBoxResult answer = MessageBox.Show(this,
                "Esta chave está ativada em outro computador.\n\n" +
                "Ao mover a licença para este PC, o computador antigo deixa de ter licença " +
                "(no próximo início do serviço após a validação online). O número de trocas é limitado.\n\nContinuar?",
                "Mover licença para este PC", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            SetBusy(true);
            ShowMessage("Movendo a licença...", false);
            try
            {
                LicenseResult result = await license.TransferAsync(pendingTransferKey, closing.Token, mailCode.Text.Trim());
                if (result.Success)
                {
                    ShowMessage("Licença movida para este PC com sucesso!", false);
                    keyTxt.Clear();
                    mailCode.Visibility = Visibility.Collapsed;
                    pendingTransferKey = null;
                    transferBtn.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ShowMessage(result.Message, true);
                    // Limite atingido (ou chave inválida): não adianta oferecer o botão de novo.
                    if (result.ErrorCode is "code_required" or "code_invalid")
                    {
                        mailCode.Visibility = Visibility.Visible;
                        mailCode.Focus();
                    }
                    else if (result.ErrorCode != null && result.ErrorCode != "server_error")
                    {
                        transferBtn.Visibility = Visibility.Collapsed;
                    }
                }
            }
            finally
            {
                SetBusy(false);
                Refresh();
            }
        }

        private async void RetryTrialBtn_Click(object sender, RoutedEventArgs e)
        {
            if (busy) return;
            SetBusy(true);
            ShowMessage("Conectando...", false);
            try
            {
                LicenseResult result = await license.StartOrRefreshTrialAsync(closing.Token);
                ShowMessage(result.Success ? "Período de teste iniciado." : result.Message, !result.Success);
            }
            finally
            {
                SetBusy(false);
                Refresh();
            }
        }

        private void ContinueTrialBtn_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
