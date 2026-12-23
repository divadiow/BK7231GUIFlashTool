using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using A = BK7231Flasher.BL602IoAnalyzer;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BK7231Flasher
{
    public partial class FormMain : Form, ILogListener
    {
        private TabPage tabPageBl602Io;
        private TextBox textBoxBl602IoOutput;
        private Button buttonBl602IoOpen;
        private Button buttonBl602IoCopy;
        private Button buttonBl602IoSave;
        private CheckBox checkBoxBl602IoShowDiagnostics;
        private CheckBox checkBoxBl602IoDeepScan;
        private Label labelBl602IoStatus;
        private BL602IoAnalyzer.AnalysisResult lastBl602IoResult;
        private string lastBl602IoPath;
        private TabControl bl602Views;
        private DataGridView bl602Grid;
        private Label bl602Notice;
        private TextBox bl602Evidence;
        private Label bl602Empty;
        private GroupBox bl602EvidenceBox;
        private bool bl602Busy;

        private void InitializeBl602IoExtractorTab()
        {
            tabPageBl602Io = new TabPage
            {
                Text = "BL602 I/O",
                UseVisualStyleBackColor = true,
                AllowDrop = true,
                Padding = new Padding(8),
            };
            tabPageBl602Io.DragEnter += TabPageBl602Io_DragEnter;
            tabPageBl602Io.DragDrop += TabPageBl602Io_DragDrop;

            FlowLayoutPanel commandBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Padding = new Padding(0),
            };

            buttonBl602IoOpen = new Button
            {
                Text = "Open dump...",
                AutoSize = true,
                Height = 26,
            };
            buttonBl602IoOpen.Click += ButtonBl602IoOpen_Click;

            buttonBl602IoCopy = new Button
            {
                Text = "Copy report",
                AutoSize = true,
                Height = 26,
                Enabled = false,
            };
            buttonBl602IoCopy.Click += ButtonBl602IoCopy_Click;

            buttonBl602IoSave = new Button
            {
                Text = "Save text...",
                AutoSize = true,
                Height = 26,
                Enabled = false,
            };
            buttonBl602IoSave.Click += ButtonBl602IoSave_Click;

            checkBoxBl602IoShowDiagnostics = new CheckBox
            {
                Text = "Show diagnostics in report",
                AutoSize = true,
                Checked = false,
                Padding = new Padding(8, 5, 0, 0),
            };
            checkBoxBl602IoShowDiagnostics.CheckedChanged += CheckBoxBl602IoShowDiagnostics_CheckedChanged;

            checkBoxBl602IoDeepScan = new CheckBox
            {
                Text = "Deep scan (headerless dumps)",
                AutoSize = true,
                Checked = false,
                Padding = new Padding(8, 5, 0, 0),
            };

            commandBar.Controls.Add(buttonBl602IoOpen);
            commandBar.Controls.Add(buttonBl602IoCopy);
            commandBar.Controls.Add(buttonBl602IoSave);
            commandBar.Controls.Add(checkBoxBl602IoShowDiagnostics);
            commandBar.Controls.Add(checkBoxBl602IoDeepScan);

            labelBl602IoStatus = new Label
            {
                Dock = DockStyle.Top, Height = Font.Height + 12, UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
                Text = "Open a BL602 dump or drop one here to inspect its GPIO assignments."
            };
            bl602Notice = new Label
            {
                Dock = DockStyle.Top, Height = 2 * Font.Height + 12, Padding = new Padding(8, 2, 8, 2),
                TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, AutoEllipsis = true,
                BackColor = SystemColors.Info, ForeColor = SystemColors.InfoText,
                Text = "Select a GPIO to inspect its evidence. The text report includes flash layout and firmware details."
            };

            bl602Views = new TabControl { Dock = DockStyle.Fill };
            var pins = new TabPage("GPIO assignments") { Padding = new Padding(3) };
            var report = new TabPage("Text report") { Padding = new Padding(3) };
            bl602Views.TabPages.Add(pins);
            bl602Views.TabPages.Add(report);

            bl602Grid = new DataGridView
            {
                Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
                AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                MultiSelect = false, RowHeadersVisible = false, BackgroundColor = SystemColors.Window,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                GridColor = SystemColors.ControlLight, AccessibleName = "BL602 GPIO assignments"
            };
            bl602Grid.RowTemplate.Height = Font.Height + 7;
            AddBl602Column("GPIO", 9, 56);
            AddBl602Column("Function", 35, 155);
            AddBl602Column("Status", 16, 98);
            AddBl602Column("Confidence", 15, 96);
            AddBl602Column("Source", 25, 120);
            bl602Grid.Columns[0].ValueType = typeof(int);
            bl602Grid.SelectionChanged += (sender, args) => ShowBl602Evidence();

            bl602Evidence = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = true,
                ScrollBars = ScrollBars.Vertical, AccessibleName = "Evidence for selected GPIO",
                BackColor = SystemColors.Window
            };
            bl602EvidenceBox = new GroupBox
            {
                Text = "Evidence for selected GPIO", Dock = DockStyle.Bottom,
                Height = Font.Height * 5 + 28, Padding = new Padding(6)
            };
            bl602EvidenceBox.Controls.Add(bl602Evidence);
            pins.Controls.Add(bl602Grid);
            pins.Controls.Add(bl602EvidenceBox);
            bl602Empty = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText,
                Text = "Open or drop a BL602 dump to see GPIO assignments here."
            };
            pins.Controls.Add(bl602Empty);
            ShowBl602Placeholder(bl602Empty.Text);
            textBoxBl602IoOutput = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = false,
                ScrollBars = ScrollBars.Both, Font = new Font(FontFamily.GenericMonospace, 9.0f),
                AccessibleName = "BL602 text report"
            };
            report.Controls.Add(textBoxBl602IoOutput);
            tabPageBl602Io.Controls.Add(bl602Views);
            tabPageBl602Io.Controls.Add(bl602Notice);
            tabPageBl602Io.Controls.Add(labelBl602IoStatus);
            tabPageBl602Io.Controls.Add(commandBar);
            int tuyaConfigTabIndex = tabControl1.TabPages.IndexOf(tabPage2);
            TabPage[] trailingTabs = new TabPage[tabControl1.TabPages.Count - tuyaConfigTabIndex];
            for (int index = 0; index < trailingTabs.Length; index++)
                trailingTabs[index] = tabControl1.TabPages[tuyaConfigTabIndex + index];
            foreach (TabPage trailingTab in trailingTabs)
                tabControl1.TabPages.Remove(trailingTab);
            tabControl1.TabPages.Add(tabPageBl602Io);
            tabControl1.TabPages.AddRange(trailingTabs);
        }

        private void TabPageBl602Io_DragEnter(object sender, DragEventArgs e)
        {
            if (!bl602Busy && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private async void TabPageBl602Io_DragDrop(object sender, DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
                return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0)
                return;
            await AnalyseBl602IoFileAsync(files[0]);
        }

        private async void ButtonBl602IoOpen_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Open BL602 full flash dump";
                dialog.Filter = "Binary flash dumps (*.bin;*.img;*.dump)|*.bin;*.img;*.dump|All files (*.*)|*.*";
                dialog.FilterIndex = 1;
                dialog.RestoreDirectory = true;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    await AnalyseBl602IoFileAsync(dialog.FileName);
            }
        }

        private void ButtonBl602IoCopy_Click(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(textBoxBl602IoOutput.Text))
                Clipboard.SetText(textBoxBl602IoOutput.Text);
        }

        private void ButtonBl602IoSave_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(textBoxBl602IoOutput.Text))
                return;
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Save BL602 I/O findings";
                dialog.Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*";
                dialog.DefaultExt = "txt";
                string baseName = string.IsNullOrWhiteSpace(lastBl602IoPath)
                    ? "BL602_IO_findings"
                    : Path.GetFileNameWithoutExtension(lastBl602IoPath) + "_IO_findings";
                dialog.FileName = baseName + ".txt";
                dialog.RestoreDirectory = true;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    File.WriteAllText(dialog.FileName, textBoxBl602IoOutput.Text);
            }
        }

        private void CheckBoxBl602IoShowDiagnostics_CheckedChanged(object sender, EventArgs e)
        {
            if (lastBl602IoResult == null)
                return;
            RenderLastBl602IoResult();
            bl602Views.SelectedIndex = 1;
        }

        private void ShowBl602Placeholder(string message)
        {
            bl602Empty.Text = message;
            bl602Empty.Visible = message != null;
            bl602Grid.Visible = bl602EvidenceBox.Visible = message == null;
        }

        private void AddBl602Column(string title, int weight, int minimum)
        {
            bl602Grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = title, Name = title, FillWeight = weight,
                MinimumWidth = minimum, SortMode = DataGridViewColumnSortMode.Automatic
            });
        }

        private static string Bl602Source(A.Finding f)
        {
            if (f.ClaimKey != null)
                return f.Kind == A.Proof.Meter && f.ConfidenceLevel == A.Confidence.VeryHigh
                    ? "Device tree + defaults" : "Device tree";
            return f.Source;
        }

        private void ShowBl602Evidence()
        {
            var result = lastBl602IoResult;
            if (result == null || bl602Grid.SelectedRows.Count == 0)
                return;
            var f = bl602Grid.SelectedRows[0].Tag as A.Finding;
            if (f == null) return;

            var text = new StringBuilder();
            text.Append("GPIO").Append(f.Pin).Append("  |  ").Append(f.Function)
                .Append("  |  ").Append(f.Source);
            foreach (int offset in f.PropertyOffsets)
                text.Append("  @ 0x").Append(offset.ToString("X"));
            text.AppendLine().AppendLine(f.Evidence);
            if (!string.IsNullOrEmpty(f.ConfidenceReason))
                text.AppendLine(f.ConfidenceReason);
            if (result.MixedUsePins.Contains(f.Pin))
                text.AppendLine("Multiple roles or directions detected. Check for mode switching.");
            if (result.FactoryPins.Contains(f.Pin))
                text.AppendLine("Factory tests also drive this pin.");
            foreach (var other in result.Findings.Where(x => x.Pin == f.Pin && x.Category == A.EvidenceClass.Diagnostic))
                text.AppendLine("Diagnostic only - " + other.Function + ". " + other.Evidence);
            bl602Evidence.Text = text.ToString().TrimEnd();
            bl602Evidence.Select(0, 0);
            bl602Evidence.ScrollToCaret();
        }

        private static string Bl602Warning(A.AnalysisResult result, int visible)
        {
            if (visible == 0)
            {
                if (result.ConditionalMeter)
                    return "No reliable assignments. Meter UART code is conditional." +
                        (result.FactoryPins.Count > 0 ? " Factory-test writes also found." : "");
                return "No device roles established. Include diagnostics in the report to inspect any remaining clues.";
            }
            if (result.Findings.Any(f => f.ConflictingDeclaration))
                return "Conflicting device-tree declarations. Check which configuration is active before assigning GPIOs.";
            if (result.MixedUsePins.Count > 0)
                return "Multiple roles or directions on " + string.Join(", ", result.MixedUsePins.OrderBy(p => p).Select(p => "GPIO" + p)) +
                    ". Check for mode switching.";
            int slots = result.Findings.Where(f => f.Kind == A.Proof.NamedOutput).Select(f => f.ClaimKey).Distinct().Count();
            if (slots > 0)
                return "Configured output slots: " + slots + ". Active count unknown. Firmware may include unused channels.";
            if (!result.LikelyAssignments.Any())
                return "Only unconfirmed roles were found. Verify these candidates against the board.";
            return "Confidence describes firmware evidence. Verify physical wiring and polarity before use.";
        }

        private void PopulateBl602Grid(A.AnalysisResult result)
        {
            var roles = result.Findings.Where(f => f.Category != A.EvidenceClass.Diagnostic)
                .OrderByDescending(f => f.Category).ThenBy(f => f.Pin).ToList();
            int likely = roles.Count(f => f.Category == A.EvidenceClass.Likely);
            int diagnostic = result.Findings.Count - roles.Count;
            string board = string.Join(", ", result.Dtbs.Select(d => d.PcbaName)
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct());
            string count = result.SwitchInitialisationCount.HasValue
                ? "   |   Switches initialised: " + result.SwitchInitialisationCount
                : result.ChannelReaderCapacity.HasValue ? "   |   Slots scanned: " + result.ChannelReaderCapacity : "";
            labelBl602IoStatus.Text = string.Format("BL602   |   {0:0.##} MiB dump{1}{2}   |   {3}",
                result.FileSize / 1048576.0, board == "" ? "" : "   |   " + board, count, result.DisplayName);
            bl602Views.TabPages[0].Text = string.Format("GPIOs  ({0} likely, {1} unconfirmed)", likely, roles.Count - likely);
            bl602Notice.Text = Bl602Warning(result, roles.Count);
            if (roles.Count == 0)
            {
                ShowBl602Placeholder("No GPIO assignments established." + Environment.NewLine +
                    (diagnostic == 0 ? "See the text report for firmware details." :
                    diagnostic + " diagnostic GPIO observations. Select Show diagnostics in report to inspect them."));
                return;
            }
            ShowBl602Placeholder(null);
            foreach (var f in roles)
            {
                string function = f.Function.Replace("Firmware-configured ", "");
                if (function.Length > 0)
                    function = char.ToUpperInvariant(function[0]) + function.Substring(1);
                var level = f.ConfidenceLevel;
                int index = bl602Grid.Rows.Add(f.Pin, function,
                    f.Category == A.EvidenceClass.Likely ? "Likely" : "Unconfirmed",
                    level == A.Confidence.VeryHigh ? "Very high" : level.ToString(), Bl602Source(f));
                var row = bl602Grid.Rows[index];
                row.Tag = f;
                if (!SystemInformation.HighContrast)
                {
                    var style = row.Cells[3].Style;
                    style.ForeColor = style.SelectionForeColor = Color.Black;
                    style.BackColor = style.SelectionBackColor =
                        level == A.Confidence.VeryHigh ? Color.FromArgb(158, 223, 187) :
                        level == A.Confidence.High ? Color.FromArgb(211, 240, 221) :
                        level == A.Confidence.Medium ? Color.FromArgb(255, 233, 179) : Color.MistyRose;
                }
            }
            bl602Grid.CurrentCell = bl602Grid.Rows[0].Cells[0];
            bl602Grid.Rows[0].Selected = true;
            ShowBl602Evidence();
        }

        private async Task AnalyseBl602IoFileAsync(string fileName)
        {
            if (bl602Busy || string.IsNullOrWhiteSpace(fileName))
                return;

            SetBl602IoBusy(true, "Reading and analysing " + Path.GetFileName(fileName) + "...");
            textBoxBl602IoOutput.Clear();
            lastBl602IoResult = null;
            lastBl602IoPath = fileName;
            bl602Grid.Rows.Clear();
            bl602Evidence.Clear();
            ShowBl602Placeholder("Analysing firmware...");
            bl602Notice.Text = "Reading configuration and application code. This can take a few seconds.";
            bl602Views.TabPages[0].Text = "GPIO assignments";
            bl602Views.SelectedIndex = 0;

            try
            {
                bool deepScan = checkBoxBl602IoDeepScan.Checked;
                BL602IoAnalyzer.AnalysisResult result = await Task.Run(() =>
                {
                    byte[] data = File.ReadAllBytes(fileName);
                    BL602IoAnalyzer.AnalysisOptions options = new BL602IoAnalyzer.AnalysisOptions
                    {
                        DeepApplicationScan = deepScan,
                        IncludeGenericPeripheralClues = true,
                    };
                    return BL602IoAnalyzer.Analyze(data, Path.GetFileName(fileName), options);
                });

                if (IsDisposed || Disposing) return;
                lastBl602IoResult = result;
                RenderLastBl602IoResult();
                PopulateBl602Grid(result);
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                ShowBl602Placeholder("Analysis failed. Open another dump to try again.");
                lastBl602IoResult = null;
                bl602Grid.Rows.Clear();
                bl602Evidence.Clear();
                bl602Notice.Text = "Could not analyse this file. See the text report for details.";
                bl602Views.SelectedIndex = 1;
                textBoxBl602IoOutput.Text = "BL602 I/O analysis failed:" + Environment.NewLine + ex;
                labelBl602IoStatus.Text = "Analysis failed: " + ex.Message;
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                    SetBl602IoBusy(false, labelBl602IoStatus.Text);
            }
        }

        private void RenderLastBl602IoResult()
        {
            if (lastBl602IoResult == null)
                return;
            textBoxBl602IoOutput.Text = lastBl602IoResult.ToPlainText(checkBoxBl602IoShowDiagnostics.Checked);
        }

        private void SetBl602IoBusy(bool busy, string status)
        {
            bl602Busy = busy;
            buttonBl602IoOpen.Enabled = !busy;
            buttonBl602IoCopy.Enabled = !busy && lastBl602IoResult != null;
            buttonBl602IoSave.Enabled = !busy && lastBl602IoResult != null;
            checkBoxBl602IoShowDiagnostics.Enabled = !busy;
            checkBoxBl602IoDeepScan.Enabled = !busy;
            labelBl602IoStatus.Text = status ?? string.Empty;
            UseWaitCursor = busy;
        }
    }
}
