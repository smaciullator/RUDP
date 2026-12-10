using RUDP.V2;
using Client;
using System.Reflection;

// Verifica headless del form reale: istanzia Form1, esegue Load (dove si ricostruisce la griglia)
// e riproduce l'operazione che lanciava InvalidOperationException ("Impossibile aggiungere righe
// a livello di codice ... in caso di associazione a dati").
internal static class Program
{
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
        if (!ok) _failures++;
    }

    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();

        using Form1 form = new();
        form.Show();
        Application.DoEvents();

        Console.WriteLine("== Form1 reale, dopo Load ==");

        Control[] found = form.Controls.Find("dgvPeers", true);
        Check(found.Length == 1 && found[0] is DataGridView, "griglia dgvPeers trovata");
        DataGridView grid = (DataGridView)found[0];

        Check(grid.DataSource is null, "binding staccato (DataSource null)");
        Check(grid.Columns.Count == 8, $"colonne ricostruite: {grid.Columns.Count}");
        Check(grid.AutoGenerateColumns == false, "AutoGenerateColumns = false");

        bool addOk = true;
        string error = "";
        try
        {
            int idx = grid.Rows.Add("npub1prova", "127.0.0.1:1", 1400, "0 KB", "0 KB", "0 KB", "0 ms");
            grid.Rows[idx].Tag = 42UL;
        }
        catch (Exception ex)
        {
            addOk = false;
            error = ex.GetType().Name + ": " + ex.Message;
        }
        Check(addOk, "Rows.Add a livello di codice" + (addOk ? "" : $" -> {error}"));
        Check(grid.Rows.Count == 1, "riga presente nella griglia");

        // la npub propria deve essere selezionabile/copiabile
        Control[] npubLabels = form.Controls.Find("lbNPub", true);
        Check(npubLabels.Length == 1 && !npubLabels[0].Visible, "Label della npub nascosta");

        TextBox? npubBox = FindNpubBox(form);
        Check(npubBox is not null, "TextBox della npub presente");
        if (npubBox is not null)
        {
            Check(npubBox.ReadOnly, "npub in sola lettura");
            Check(npubBox.ShortcutsEnabled, "Ctrl+C abilitato");
            Check(npubBox.ContextMenuStrip is not null, "menu contestuale 'Copia npub' presente");
            Check(npubBox.BorderStyle == BorderStyle.FixedSingle, "bordo visibile (sembra un campo)");
        }

        // contatore di velocita': verifica matematica con campioni sintetici
        RateCounter rc = new(0);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long oneSecond = System.Diagnostics.Stopwatch.Frequency;
        rc.Sample(0, 0, t0);
        double v1 = rc.Sample(1000, 10, t0 + oneSecond);          // 1000 B in 1 s
        double v2 = rc.Sample(3000, 30, t0 + oneSecond * 3);      // 2000 B in 2 s
        double v3 = rc.Sample(100, 1, t0 + oneSecond * 4);        // contatore calato -> reset
        Check(Math.Abs(v1 - 1000) < 1, $"1 KB in 1 s -> {v1:F0} B/s");
        Check(Math.Abs(v2 - 1000) < 1, $"2 KB in 2 s -> {v2:F0} B/s");
        Check(Math.Abs(v3) < 0.001, "contatore azzerato -> 0, nessun picco negativo");
        Check(RateCounter.Format(1536) == "1,5 KB/s" || RateCounter.Format(1536).EndsWith("KB/s"),
            $"formattazione: {RateCounter.Format(1536)} / {RateCounter.Format(3 * 1024 * 1024)}");

        form.Close();
        Application.DoEvents();

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "TUTTI I TEST PASSATI" : $"{_failures} TEST FALLITI");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Cerca fra i discendenti una TextBox readonly che contiene la npub (quella creata a runtime).</summary>
    private static TextBox? FindNpubBox(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is TextBox tb && tb.ReadOnly && tb.ContextMenuStrip is not null &&
                tb.ContextMenuStrip.Items.Count > 0 &&
                tb.ContextMenuStrip.Items[0].Text == "Copia npub")
                return tb;

            TextBox? nested = FindNpubBox(c);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}
