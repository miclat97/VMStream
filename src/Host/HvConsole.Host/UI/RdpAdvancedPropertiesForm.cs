// ============================================================================
// RdpAdvancedPropertiesForm.cs - Quick editor for rdp_advanced_properties.txt
// Edits/validates the "Name = Value : type" mstscax.dll extended properties
// applied on every console connection (takes effect on the next connect).
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using HvConsole.Host.Rdp;

namespace HvConsole.Host.UI;

public sealed class RdpAdvancedPropertiesForm : Form
{
    private readonly TextBox _txtEditor;
    private readonly Label _lblStatus;

    public RdpAdvancedPropertiesForm()
    {
        Text = "VMStream - RDP Extended Properties";
        ClientSize = new Size(900, 620);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(15, 23, 42);
        ForeColor = Color.FromArgb(241, 245, 249);
        Font = new Font("Segoe UI", 9.5f);

        var lblHeader = new Label
        {
            Dock = DockStyle.Top,
            Height = 46,
            Padding = new Padding(12, 6, 12, 0),
            ForeColor = Color.FromArgb(148, 163, 184),
            Text = $"{Path.GetFullPath(RdpAdvancedProperties.FilePath)}\n" +
                   $"Name = Value : type   (types: {string.Join(", ", RdpAdvancedProperties.SupportedTypes)})   " +
                   "Placeholders: {VmId} {VmName} {Server}   Applied on the next console connection."
        };

        _txtEditor = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            AcceptsReturn = true,
            AcceptsTab = true,
            WordWrap = false,
            ScrollBars = ScrollBars.Both,
            Font = new Font("Consolas", 10f),
            BackColor = Color.FromArgb(10, 15, 29),
            ForeColor = Color.FromArgb(226, 232, 240),
            BorderStyle = BorderStyle.None,
            Text = RdpAdvancedProperties.ReadFileText().Replace("\r\n", "\n").Replace("\n", "\r\n")
        };

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            BackColor = Color.FromArgb(10, 15, 29)
        };

        _lblStatus = new Label
        {
            AutoSize = false,
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
            Location = new Point(12, 8),
            Size = new Size(430, 36),
            ForeColor = Color.FromArgb(148, 163, 184),
            TextAlign = ContentAlignment.MiddleLeft
        };

        Button btnLog = CreateButton("Last Apply Log", 470);
        btnLog.Click += (_, _) => OpenInShell(RdpAdvancedProperties.LogFilePath);

        Button btnValidate = CreateButton("Validate", 590);
        btnValidate.Click += (_, _) => Validate(out _);

        Button btnSave = CreateButton("Save", 680);
        btnSave.BackColor = Color.FromArgb(2, 132, 199);
        btnSave.Click += (_, _) => SaveFile();

        Button btnClose = CreateButton("Close", 770);
        btnClose.Click += (_, _) => Close();

        bottomPanel.Controls.AddRange(new Control[] { _lblStatus, btnLog, btnValidate, btnSave, btnClose });

        Controls.Add(_txtEditor);
        Controls.Add(bottomPanel);
        Controls.Add(lblHeader);

        Validate(out _);
    }

    private static Button CreateButton(string text, int x)
    {
        var button = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(30, 41, 59),
            ForeColor = Color.FromArgb(226, 232, 240),
            Anchor = AnchorStyles.Right | AnchorStyles.Top,
            Location = new Point(x, 10),
            Size = new Size(text.Length > 10 ? 112 : 84, 32)
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(71, 85, 105);
        return button;
    }

    private bool Validate(out int propertyCount)
    {
        var errors = new List<string>();
        propertyCount = RdpAdvancedProperties.Parse(_txtEditor.Text, null, errors).Count;

        if (errors.Count == 0)
        {
            _lblStatus.ForeColor = Color.FromArgb(74, 222, 128);
            _lblStatus.Text = $"OK - {propertyCount} propert{(propertyCount == 1 ? "y" : "ies")} will be applied.";
            return true;
        }

        _lblStatus.ForeColor = Color.FromArgb(248, 113, 113);
        _lblStatus.Text = $"{errors.Count} error(s): {string.Join("  |  ", errors)}";
        return false;
    }

    private void SaveFile()
    {
        if (!Validate(out _) &&
            MessageBox.Show(this, "The file contains invalid lines (they will be skipped). Save anyway?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            RdpAdvancedProperties.WriteFileText(_txtEditor.Text);
            _lblStatus.ForeColor = Color.FromArgb(74, 222, 128);
            _lblStatus.Text = "Saved - applied on the next console connection.";
        }
        catch (Exception ex)
        {
            _lblStatus.ForeColor = Color.FromArgb(248, 113, 113);
            _lblStatus.Text = $"Save failed: {ex.Message}";
        }
    }

    private void OpenInShell(string path)
    {
        if (!File.Exists(path))
        {
            _lblStatus.ForeColor = Color.FromArgb(251, 191, 36);
            _lblStatus.Text = "No apply log yet - connect to a VM first.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _lblStatus.Text = ex.Message;
        }
    }
}
