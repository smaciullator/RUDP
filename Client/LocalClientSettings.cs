using RUDP.V2.Signaling;

namespace Client
{
    /// <summary>
    /// Impostazioni del client v2. I tre campi signaling server vogliono il formato
    /// <c>npub@ip:porta</c>: la v2 verifica l'identita' del server nell'handshake, quindi il solo
    /// endpoint non basta piu'.
    /// </summary>
    public partial class LocalClientSettings : Form
    {
        public LocalClientSettings()
        {
            InitializeComponent();
        }

        private void LocalSignalingServer_Load(object sender, EventArgs e)
        {
            tbMaxUploadSpeed.Text = Properties.Settings.Default.MaxUploadSpeed.ToString();
            tbPortNumber.Text = Properties.Settings.Default.ServerPort.ToString();
            tbSignalingServer1.Text = Properties.Settings.Default.SigServer1;
            tbSignalingServer2.Text = Properties.Settings.Default.SigServer2;
            tbSignalingServer3.Text = Properties.Settings.Default.SigServer3;
        }

        private void tbPortNumber_Leave(object sender, EventArgs e)
        {
            int.TryParse(tbPortNumber.Text, out int port);
            if (port <= 0 || port > ushort.MaxValue)
                tbPortNumber.Text = Properties.Settings.Default.ServerPort.ToString();
        }

        private void tbMaxUploadSpeed_Leave(object sender, EventArgs e)
        {
            int.TryParse(tbMaxUploadSpeed.Text, out int limit);
            if (limit < 0)
                tbMaxUploadSpeed.Text = Properties.Settings.Default.MaxUploadSpeed.ToString();
        }

        private void tbSignalingServer1_Leave(object sender, EventArgs e) =>
            ValidateField(tbSignalingServer1, Properties.Settings.Default.SigServer1);

        private void tbSignalingServer2_Leave(object sender, EventArgs e) =>
            ValidateField(tbSignalingServer2, Properties.Settings.Default.SigServer2);

        private void tbSignalingServer3_Leave(object sender, EventArgs e) =>
            ValidateField(tbSignalingServer3, Properties.Settings.Default.SigServer3);

        /// <summary>
        /// Valida il formato npub@ip:porta. Un campo vuoto e' ammesso (server non configurato).
        /// In caso di errore ripristina l'ultimo valore salvato e spiega cosa manca.
        /// </summary>
        private static bool ValidateField(TextBox box, string? previous)
        {
            if (string.IsNullOrWhiteSpace(box.Text))
                return true;

            if (ServerRefParser.TryParse(box.Text, out SignalingServerRef? sref, out string? error))
            {
                box.Text = ServerRefParser.Format0(sref!);
                return true;
            }

            MessageBox.Show(
                $"Formato non valido: {error}\n\nAtteso: {ServerRefParser.Format}\nEsempio: npub1...@127.0.0.1:40001",
                "Signaling server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            box.Text = previous ?? "";
            return false;
        }

        private void btnSaveConfigs_Click(object sender, EventArgs e)
        {
            // se uno dei tre campi non e' valido non si salva nulla (l'errore e' gia' stato mostrato)
            if (!ValidateField(tbSignalingServer1, Properties.Settings.Default.SigServer1) ||
                !ValidateField(tbSignalingServer2, Properties.Settings.Default.SigServer2) ||
                !ValidateField(tbSignalingServer3, Properties.Settings.Default.SigServer3))
                return;

            int.TryParse(tbMaxUploadSpeed.Text, out int maxUploadSpeed);
            int.TryParse(tbPortNumber.Text, out int port);

            Properties.Settings.Default.SigServer1 = tbSignalingServer1.Text.Trim();
            Properties.Settings.Default.SigServer2 = tbSignalingServer2.Text.Trim();
            Properties.Settings.Default.SigServer3 = tbSignalingServer3.Text.Trim();
            Properties.Settings.Default.MaxUploadSpeed = maxUploadSpeed;
            Properties.Settings.Default.ServerPort = port;
            Properties.Settings.Default.Save();
            Close();
        }
    }
}
