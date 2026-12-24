using System;
using System.Drawing;
using System.Windows.Forms;

namespace AudioBridge
{
    /// <summary>Asks whether a phone may play audio here. The code must match the one on the phone.</summary>
    internal sealed class PairDialog : Form
    {
        private readonly PairingRequest request;
        private readonly Label hint = new Label();
        private readonly Button allow = new Button();
        private readonly Button reject = new Button();
        private readonly Timer timer = new Timer();

        public PairDialog(PairingRequest request)
        {
            this.request = request;
            Text = "Audio Bridge: new phone";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var stack = new FlowLayoutPanel();
            stack.FlowDirection = FlowDirection.TopDown;
            stack.WrapContents = false;
            stack.AutoSize = true;
            stack.Padding = new Padding(16);

            var question = new Label();
            question.UseMnemonic = false;
            question.Text = "“" + request.PhoneName + "” wants to play its audio on this PC.\nDoes the phone show this code?";
            question.AutoSize = true;
            question.MaximumSize = new Size(380, 0);
            stack.Controls.Add(question);

            var code = new Label();
            code.Text = request.Code;
            code.Font = new Font("Consolas", 28f, FontStyle.Bold);
            code.AutoSize = true;
            code.Margin = new Padding(3, 12, 3, 12);
            stack.Controls.Add(code);

            hint.Text = "Allow it only if both codes are the same.";
            hint.ForeColor = SystemColors.GrayText;
            hint.AutoSize = true;
            hint.MaximumSize = new Size(380, 0);
            stack.Controls.Add(hint);

            var buttons = new FlowLayoutPanel();
            buttons.AutoSize = true;
            buttons.Margin = new Padding(0, 12, 0, 0);
            allow.Text = "Codes match, allow";
            allow.AutoSize = true;
            allow.Click += delegate { Allow(); };
            reject.Text = "Don't allow";
            reject.AutoSize = true;
            reject.Click += delegate { Close(); };
            buttons.Controls.Add(allow);
            buttons.Controls.Add(reject);
            stack.Controls.Add(buttons);
            Controls.Add(stack);
            CancelButton = reject;          // no default button: Enter must not allow a phone by accident
            ActiveControl = reject;

            timer.Interval = 200;
            timer.Tick += delegate { if (request.Completed || request.Expired) Close(); };
            timer.Start();
        }

        private void Allow()
        {
            request.Decision = PairingRequest.Allowed;
            allow.Enabled = false;
            hint.Text = "Now tap “Codes match” on the phone.";
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Dispose();
            if (!request.Completed) request.Decision = PairingRequest.Rejected;
            base.OnFormClosed(e);
        }
    }
}
