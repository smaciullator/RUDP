using RUDP.Keys;
using System.Diagnostics;
using RUDP.V2;
using RUDP.V2.Signaling;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Client
{
    /// <summary>
    /// Client WinForms migrato allo stack v2: identita' npub, signaling firmato/cifrato,
    /// connessione al peer per npub, stream affidabile/stream, file con verifica sha256.
    /// La griglia viene costruita a runtime per non dipendere dal Designer della v1.
    /// </summary>
    public partial class Form1 : Form
    {
        private RudpPeerSession? _session;
        private readonly ConcurrentDictionary<ulong, RudpConnection> _peers = new();
        private readonly ConcurrentDictionary<ulong, PeerRates> _rates = new();

        private sealed class PeerRates
        {
            public readonly RateCounter Up = new();
            public readonly RateCounter Down = new();
        }
        private System.Windows.Forms.Timer? _uiTimer;
        private TextBox? _tbPeerNPub;
        private TextBox? _tbMyNPub;
        private ToolTip? _toolTip;
        private volatile bool _sending;

        private const int ColPeer = 0;
        private const int ColEndPoint = 1;
        private const int ColMtu = 2;
        private const int ColUp = 3;
        private const int ColDown = 4;
        private const int ColCwnd = 5;
        private const int ColRtt = 6;
        private const int ColDisconnect = 7;

        public Form1()
        {
            InitializeComponent();
        }

        private void Form1_Load(object sender, EventArgs e)
        {
            BuildPeerBar();
            BuildPeersGrid();
            ReplaceNpubLabel();
        }

        // ------------------------------------------------------------ UI costruita a runtime

        private void BuildPeerBar()
        {
            Panel bar = new() { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(6) };
            _tbPeerNPub = new TextBox { Left = 6, Top = 6, Width = 520, PlaceholderText = "npub del peer" };
            Button btnConnect = new() { Left = 532, Top = 4, Width = 90, Text = "Connect" };
            Button btnGrant = new() { Left = 628, Top = 4, Width = 90, Text = "Grant" };

            btnConnect.Click += async (_, _) => await ConnectToPeerAsync();
            btnGrant.Click += (_, _) =>
            {
                if (_session is null || string.IsNullOrWhiteSpace(_tbPeerNPub?.Text))
                    return;
                try
                {
                    _session.Grant(_tbPeerNPub!.Text.Trim());
                    lbMessage.Text = "annuncio (cifrato) pubblicato verso il peer";
                }
                catch (Exception ex)
                {
                    lbMessage.Text = "npub non valido: " + ex.Message;
                }
            };

            bar.Controls.Add(_tbPeerNPub);
            bar.Controls.Add(btnConnect);
            bar.Controls.Add(btnGrant);
            if (tabs.TabPages.Count > 0)
                tabs.TabPages[0].Controls.Add(bar);
        }

        /// <summary>
        /// La npub propria deve essere leggibile e copiabile: una Label non permette la selezione.
        /// La sostituiamo a runtime con una TextBox readonly (stesse coordinate) + copia con
        /// doppio clic o menu contestuale.
        /// </summary>
        private void ReplaceNpubLabel()
        {
            if (lbNPub.Parent is null || _tbMyNPub is not null)
                return;

            _tbMyNPub = new TextBox
            {
                Location = new Point(lbNPub.Left, Math.Max(0, lbNPub.Top - 3)),
                Size = new Size(430, 20),
                ReadOnly = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = SystemColors.Window,
                Font = new Font(FontFamily.GenericMonospace, 8.25f),
                TabStop = false,
                ShortcutsEnabled = true,
                Text = lbNPub.Text
            };

            ContextMenuStrip menu = new();
            ToolStripMenuItem copy = new("Copia npub");
            copy.Click += (_, _) => CopyMyNPub();
            menu.Items.Add(copy);
            _tbMyNPub.ContextMenuStrip = menu;

            _tbMyNPub.MouseDoubleClick += (_, _) => CopyMyNPub();

            _toolTip = new ToolTip();
            _toolTip.SetToolTip(_tbMyNPub, "Seleziona e copia (Ctrl+C), doppio clic per copiare tutta la npub");

            lbNPub.Parent.Controls.Add(_tbMyNPub);
            _tbMyNPub.BringToFront();
            lbNPub.Visible = false;
        }

        private void SetMyNPubText(string text)
        {
            if (_tbMyNPub is not null)
                _tbMyNPub.Text = text;
            lbNPub.Text = text;
        }

        private void CopyMyNPub()
        {
            string npub = _tbMyNPub?.Text ?? "";
            if (npub.Length == 0)
                return;
            try
            {
                Clipboard.SetText(npub);
                lbMessage.Text = "npub copiato negli appunti";
            }
            catch (Exception ex)
            {
                lbMessage.Text = "copia negli appunti fallita: " + ex.Message;
            }
        }

        private void BuildPeersGrid()
        {
            // La griglia del Designer e' data-bound (DataSource = bsPeers): con un DataSource attivo
            // DataGridView non permette ne' Rows.Clear() ne' Rows.Add(). Va staccato per primo.
            dgvPeers.DataSource = null;
            bsPeers.DataSource = null;
            dgvPeers.Columns.Clear();
            dgvPeers.AutoGenerateColumns = false;
            dgvPeers.AllowUserToAddRows = false;
            dgvPeers.ReadOnly = true;

            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Peer (npub)", Width = 300 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Endpoint", Width = 160 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "MTU", Width = 60 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Upload/s", Width = 95 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Download/s", Width = 95 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "cwnd", Width = 90 });
            dgvPeers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "srtt", Width = 70 });
            dgvPeers.Columns.Add(new DataGridViewButtonColumn { HeaderText = "Disconnect", Width = 90, Text = "Close", UseColumnTextForButtonValue = true });
        }

        // ------------------------------------------------------------ ciclo di vita

        private async void btnToggleSocket_Click(object sender, EventArgs e)
        {
            Cursor = Cursors.WaitCursor;
            lbMessage.Text = "";

            if (_session is null)
            {
                await StartSessionAsync();
            }
            else
            {
                if (MessageBox.Show("Do you want to stop the current Client instance?", "Attention",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.No)
                {
                    Cursor = Cursors.Default;
                    return;
                }
                StopSession();
            }

            tabs.Enabled = _session is not null;
            Cursor = Cursors.Default;
        }

        private async Task StartSessionAsync()
        {
            if (Properties.Settings.Default.ServerPort <= 0)
            {
                lbMessage.Text = "Port number not properly set";
                return;
            }
            if (string.IsNullOrEmpty(Properties.Settings.Default.NSecBech32))
            {
                lbMessage.Text = "Key Pair (NSec/Npub) not properly set";
                return;
            }

            List<SignalingServerRef> servers = new();
            foreach (string? entry in new[]
                     {
                         Properties.Settings.Default.SigServer1,
                         Properties.Settings.Default.SigServer2,
                         Properties.Settings.Default.SigServer3
                     })
            {
                if (string.IsNullOrWhiteSpace(entry))
                    continue;
                if (!ServerRefParser.TryParse(entry, out SignalingServerRef? sref, out string? parseError))
                {
                    lbMessage.Text = $"SigServer in formato errato: {parseError} (atteso {ServerRefParser.Format})";
                    return;
                }
                servers.Add(sref!);
            }
            if (servers.Count == 0)
            {
                lbMessage.Text = "Nessun signaling server configurato (npub@ip:porta)";
                return;
            }

            _session = new RudpPeerSession(Properties.Settings.Default.NSecBech32,
                Properties.Settings.Default.ServerPort, servers, maxMtu: 1500);

            _session.Log += m => OnUi(() => lbMessage.Text = m);
            _session.PeerConnected += conn => OnUi(() => OnPeerConnected(conn));
            _session.FileReceived += (conn, args) => OnUi(() =>
                lbMessage.Text = args.HashVerified
                    ? $"File ricevuto: {args.Path} ({args.Size} byte)"
                    : "File ricevuto ma hash NON valido: scartato");
            _session.DataReceived += (conn, streamId, data) => OnUi(() =>
                lbLastPktReceived.Text = $"stream {streamId}: {data.Length} byte");

            try
            {
                await _session.StartAsync();
            }
            catch (Exception ex)
            {
                lbMessage.Text = "Avvio fallito: " + ex.Message;
                _session.Dispose();
                _session = null;
                return;
            }

            SetMyNPubText(_session.NPubBech32);
            lbStatus.Text = "Running";
            lbLocalEndPoint.Text = _session.Endpoint.LocalEndPoint?.ToString() ?? "-";
            btnToggleSocket.Text = "Stop";
            btnToggleSocket.BackColor = Color.IndianRed;

            _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _uiTimer.Tick += (_, _) => RefreshPeers();
            _uiTimer.Start();
        }

        private void StopSession()
        {
            _uiTimer?.Stop();
            _uiTimer?.Dispose();
            _uiTimer = null;
            _sending = false;

            _session?.Dispose();
            _session = null;
            _peers.Clear();
            _rates.Clear();
            dgvPeers.Rows.Clear();

            SetMyNPubText("");
            lbStatus.Text = "";
            lbLocalEndPoint.Text = "";
            lbTotConnectedSigServers.Text = "0";
            lbTotConnectedPeers.Text = "0";
            lbBytesUpload.Text = "0";
            lbPacketsUpload.Text = "0";
            lbBytesDownload.Text = "0";
            lbPacketsDownload.Text = "0";

            btnToggleSocket.Text = "Start";
            btnToggleSocket.BackColor = Color.LightGreen;
            tabs.SelectedIndex = 0;
        }

        private void OnPeerConnected(RudpConnection conn)
        {
            _peers[conn.ConnectionId] = conn;
            lbMessage.Text = $"Peer connesso: {conn.RemoteNPubBech32}";
            RefreshPeers();
        }

        private void RefreshPeers()
        {
            if (_session is null)
                return;

            try
            {
                if (dgvPeers.DataSource is not null)
                    dgvPeers.DataSource = null; // difesa: mai lasciare la griglia legata

                ulong? selected = dgvPeers.SelectedRows.Count > 0
                    ? dgvPeers.SelectedRows[0].Tag as ulong?
                    : null;

                dgvPeers.Rows.Clear();
                long now = Stopwatch.GetTimestamp();
                double upBytes = 0, downBytes = 0, upPkts = 0, downPkts = 0;

                foreach (RudpConnection c in _peers.Values.ToArray())
                {
                    if (c.Closed)
                    {
                        _peers.TryRemove(c.ConnectionId, out _);
                        _rates.TryRemove(c.ConnectionId, out _);
                        continue;
                    }

                    // contatori per secondo: cumulativo -> velocita' sull'intervallo
                    PeerRates rates = _rates.GetOrAdd(c.ConnectionId, _ => new PeerRates());
                    double up = rates.Up.Sample(c.BytesSent, c.PacketsSent, now);
                    double down = rates.Down.Sample(c.BytesReceived, c.PacketsReceived, now);
                    upBytes += up;
                    downBytes += down;
                    upPkts += rates.Up.PacketsPerSecond;
                    downPkts += rates.Down.PacketsPerSecond;

                    int idx = dgvPeers.Rows.Add(
                        c.RemoteNPubBech32,
                        c.RemoteEndPoint?.ToString() ?? "",
                        c.PathMtu,
                        RateCounter.Format(up),
                        RateCounter.Format(down),
                        $"{c.Cwnd / 1024.0:F1} KB",
                        $"{c.SrttMs:F1} ms");
                    dgvPeers.Rows[idx].Tag = c.ConnectionId;

                    if (selected is not null && (ulong)selected == c.ConnectionId)
                        dgvPeers.Rows[idx].Selected = true;
                }

                // label di riepilogo: velocita' aggregate, non piu' totali cumulativi
                lbBytesUpload.Text = RateCounter.Format(upBytes);
                lbPacketsUpload.Text = $"{upPkts:N0} pkt/s";
                lbBytesDownload.Text = RateCounter.Format(downBytes);
                lbPacketsDownload.Text = $"{downPkts:N0} pkt/s";
            }
            catch (Exception ex)
            {
                // un problema di disegno non deve interrompere la connessione in corso
                lbMessage.Text = "aggiornamento griglia fallito: " + ex.Message;
            }

            lbTotConnectedPeers.Text = _peers.Count.ToString();
            lbTotConnectedSigServers.Text = "1+";
        }

        private void OnUi(Action action)
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            try
            {
                BeginInvoke((MethodInvoker)(() => action()));
            }
            catch (InvalidOperationException)
            {
                // form in chiusura
            }
        }

        // ------------------------------------------------------------ connessione peer

        private async Task ConnectToPeerAsync()
        {
            if (_session is null)
            {
                lbMessage.Text = "Avvia prima la sessione";
                return;
            }
            string npub = _tbPeerNPub?.Text.Trim() ?? "";
            if (npub.Length == 0)
            {
                lbMessage.Text = "Inserisci l'npub del peer";
                return;
            }

            try
            {
                lbMessage.Text = "connessione in corso...";
                RudpConnection conn = await _session.ConnectAsync(npub, 20000);
                _peers[conn.ConnectionId] = conn;
                lbMessage.Text = $"Connesso a {npub} ({conn.RemoteEndPoint})";
                RefreshPeers();
            }
            catch (Exception ex)
            {
                lbMessage.Text = $"Connessione fallita: {ex.Message}";
            }
        }

        // ------------------------------------------------------------ invio

        private int DataSize()
        {
            int.TryParse(tbDataSize.Text, out int dataSize);
            return dataSize <= 0 ? 500 : dataSize;
        }

        private void btnSendDataOnce_Click(object sender, EventArgs e)
        {
            if (_session is null)
                return;
            byte[] payload = new byte[DataSize()];
            foreach (RudpConnection conn in _peers.Values)
                _session.Send(conn, payload);
        }

        private void btnSendDataContinuosly_Click(object sender, EventArgs e)
        {
            if (_session is null)
                return;

            if (_sending)
            {
                _sending = false;
                btnSendDataContinuosly.Text = "Send Data Continuosly";
                return;
            }

            _sending = true;
            btnSendDataContinuosly.Text = "Sending...";
            int size = DataSize();
            _ = Task.Run(async () =>
            {
                byte[] payload = new byte[size];
                while (_sending && _session is not null)
                {
                    foreach (RudpConnection conn in _peers.Values.ToArray())
                        _session.Send(conn, payload);
                    await Task.Delay(1);
                }
                OnUi(() => btnSendDataContinuosly.Text = "Send Data Continuosly");
            });
        }

        private void btnSendStream_Click(object sender, EventArgs e)
        {
            if (_session is null)
                return;

            if (_sending)
            {
                _sending = false;
                btnSendStream.Text = "Send Stream";
                return;
            }

            _sending = true;
            btnSendStream.Text = "Sending...";
            int size = DataSize();
            _ = Task.Run(async () =>
            {
                byte[] payload = new byte[size];
                while (_sending && _session is not null)
                {
                    foreach (RudpConnection conn in _peers.Values.ToArray())
                        _session.SendUnreliable(conn, payload);
                    await Task.Delay(1);
                }
                OnUi(() => btnSendStream.Text = "Send Stream");
            });
        }

        private async void btnSendFile_Click(object sender, EventArgs e)
        {
            if (_session is null || _peers.IsEmpty)
            {
                lbMessage.Text = "Nessun peer connesso";
                return;
            }

            using OpenFileDialog dialog = new() { Title = "File da inviare" };
            if (dialog.ShowDialog() != DialogResult.OK)
                return;

            try
            {
                lbMessage.Text = $"Invio {Path.GetFileName(dialog.FileName)}...";
                RudpConnection conn = _peers.Values.First();
                ulong sent = await _session.SendFileAsync(conn, dialog.FileName);
                lbMessage.Text = $"File inviato: {sent} byte";
            }
            catch (Exception ex)
            {
                lbMessage.Text = "Invio file fallito: " + ex.Message;
            }
        }

        private void dgvPeers_CellContentClick(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != ColDisconnect || e.RowIndex < 0 || e.RowIndex >= dgvPeers.Rows.Count)
                return;
            if (dgvPeers.Rows[e.RowIndex].Tag is not ulong connId)
                return;
            if (MessageBox.Show("Chiudere la connessione con questo peer?", "Attention",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.No)
                return;

            if (_peers.TryRemove(connId, out RudpConnection? conn))
                conn.Close("chiusa dall'utente");
            RefreshPeers();
        }

        // ------------------------------------------------------------ menu

        private void keysManagerToolStripMenuItem_Click(object sender, EventArgs e)
        {
            new KeysManagement().ShowDialog();
        }

        private void clientToolStripMenuItem_Click(object sender, EventArgs e)
        {
            new LocalClientSettings().ShowDialog();
        }

        private void nostrContactsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(Properties.Settings.Default.NSecBech32))
            {
                lbMessage.Text = "Key Pair (NSec/Npub) not properly set";
                return;
            }
            new NostrContacts(null).ShowDialog();
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            _sending = false;
            _uiTimer?.Stop();
            _session?.Dispose();
            _session = null;
        }

        // ------------------------------------------------------------ helpers

    }
}
