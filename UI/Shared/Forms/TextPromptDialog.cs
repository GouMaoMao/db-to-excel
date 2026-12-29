using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.Services;
using DB2Sheet.UI.Ai;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>收集单行输入和可选的附加勾选。</summary>
    /// <remarks>
    /// 输入弹窗只返回文本和可选的附加勾选，不直接执行业务保存或写入。
    /// 只读说明和纯勾选提示改用 <see cref="MessageDialog"/>。调用方负责业务校验，校验失败时对话窗留在原地。
    /// </remarks>
    internal sealed class TextPromptDialog : AppForm
    {
        private const int ContentPadding = 16;
        private readonly TextBox _valueTextBox;
        private readonly CheckBox[] _checkBoxes;
        private readonly Func<string, string> _validate;
        private readonly TableLayoutPanel _fields;
        private readonly Panel _viewport;
        private readonly Panel _contentHost;
        private readonly TableLayoutPanel _outerRoot;
        private readonly DialogActionBar _actionBar;
        private readonly AiNameSuggestionBar _aiBar;
        private readonly AiNameTargetKind _aiKind;

        /// <summary>创建文本输入弹窗。</summary>
        /// <param name="title">完整窗口标题。</param>
        /// <param name="label">输入框标签。</param>
        /// <param name="value">初始值。</param>
        /// <param name="checkText">附加勾选的文字。为空时不显示勾选框。</param>
        /// <param name="validate">确认前的校验。返回空表示通过，否则返回要提示的说明。</param>
        private TextPromptDialog(string title, string label, string value, string checkText, Func<string, string> validate, AiNameSuggestionRequest ai = null)
            : this(
                title,
                label,
                value,
                string.IsNullOrEmpty(checkText) ? new string[0] : new[] { checkText },
                string.IsNullOrEmpty(checkText) ? new bool[0] : new[] { false },
                validate,
                ai)
        {
        }

        private TextPromptDialog(
            string title,
            string label,
            string value,
            string[] checkTexts,
            bool[] defaultChecks,
            Func<string, string> validate,
            AiNameSuggestionRequest ai = null)
            : this(title, label, value, checkTexts, defaultChecks, validate, ai, null)
        {
        }

        private TextPromptDialog(
            string title,
            string label,
            string value,
            string[] checkTexts,
            bool[] defaultChecks,
            Func<string, string> validate,
            AiNameSuggestionRequest ai,
            string checkSectionTitle)
        {
            if (checkTexts == null) throw new ArgumentNullException(nameof(checkTexts));
            if (defaultChecks == null) throw new ArgumentNullException(nameof(defaultChecks));
            if (checkTexts.Length != defaultChecks.Length) throw new ArgumentException("勾选项和默认值数量不匹配。");
            int checkCount = checkTexts.Length;
            bool withAi = ai != null && ai.Context != null && AiNameSuggestionService.HasAvailableModels(ai.Assistant);
            int initialHeight = checkCount == 0
                ? (withAi ? 204 : 184)
                : (withAi ? 254 : 234) + checkCount * 26;
            int minHeight = checkCount == 0
                ? (withAi ? 192 : 176)
                : (withAi ? 234 : 216) + checkCount * 24;
            InitializeWindow(
                title,
                520,
                initialHeight,
                new Size(440, minHeight),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            _validate = validate;

            Label promptLabel = new WrapLabel
            {
                Text = label,
                Margin = new Padding(0, 0, 0, 6)
            };
            _valueTextBox = new TextBox
            {
                Dock = DockStyle.Top,
                Margin = Padding.Empty,
                Text = value ?? string.Empty
            };
            _checkBoxes = new CheckBox[checkCount];
            for (int index = 0; index < checkCount; index++)
            {
                _checkBoxes[index] = new CheckBox
                {
                    Text = checkTexts[index] ?? string.Empty,
                    AutoSize = true,
                    Margin = new Padding(0, index == 0 ? 2 : 8, 0, 0),
                    Checked = defaultChecks[index]
                };
            }

            DialogActionButton okButton = new DialogActionButton("确定", DialogResult.None, true);
            DialogActionButton cancelButton = new DialogActionButton("取消", DialogResult.Cancel, false);
            okButton.Click += OkButtonClick;
            _actionBar = new DialogActionBar(okButton, cancelButton);

            int sectionHeaderRows = checkCount > 0 ? 2 : 0;
            List<RowStyle> rows = new List<RowStyle>
            {
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize)
            };
            for (int index = 0; index < sectionHeaderRows + checkCount; index++)
                rows.Add(new RowStyle(SizeType.AutoSize));
            _fields = CreateRootTable(rows.ToArray());
            _fields.Dock = DockStyle.Top;
            _fields.AutoSize = true;
            _fields.Margin = new Padding(0, 0, 0, 4);
            _fields.Padding = Padding.Empty;
            _fields.Controls.Add(promptLabel, 0, 0);
            Control valueControl;
            if (withAi)
            {
                _aiKind = ai.Context.Kind;
                _aiBar = new AiNameSuggestionBar(ai);
                _aiBar.SuggestionChosen += SuggestionChosen;
                valueControl = _aiBar.CreateInputHost(_valueTextBox);
            }
            else
            {
                valueControl = new InputFrame(_valueTextBox);
            }
            _fields.Controls.Add(valueControl, 0, 1);
            if (checkCount > 0)
            {
                Panel divider = new Panel
                {
                    Dock = DockStyle.Top,
                    Height = 1,
                    BackColor = AppPresentation.SoftBorderColor,
                    Margin = new Padding(0, 14, 0, 10)
                };
                Label sectionLabel = new Label
                {
                    Text = string.IsNullOrWhiteSpace(checkSectionTitle)
                        ? AppPresentation.PromptDefaultOptionsSectionTitle
                        : checkSectionTitle.Trim(),
                    AutoSize = true,
                    ForeColor = AppPresentation.SettingsPageDescriptionColor,
                    Margin = new Padding(0, 0, 0, 6)
                };
                _fields.Controls.Add(divider, 0, 2);
                _fields.Controls.Add(sectionLabel, 0, 3);
                for (int index = 0; index < checkCount; index++)
                    _fields.Controls.Add(_checkBoxes[index], 0, 4 + index);
            }
            _viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            _viewport.Controls.Add(_fields);
            _contentHost = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(ContentPadding),
                Margin = Padding.Empty
            };
            _contentHost.Controls.Add(_viewport);
            _outerRoot = DialogActionBar.CreateShell(_contentHost, _actionBar);

            Controls.Add(_outerRoot);
            AcceptButton = okButton;
            CancelButton = cancelButton;
            Shown += (sender, args) =>
            {
                if (_valueTextBox != null)
                {
                    _valueTextBox.SelectionStart = 0;
                    _valueTextBox.SelectionLength = _valueTextBox.TextLength;
                    _valueTextBox.Focus();
                }
            };
        }

        /// <summary>按实际内容增加首选高度；工作区不足时字段滚动，确认与取消始终留在外部。</summary>
        protected override void PrepareFirstShow()
        {
            base.PrepareFirstShow();
            AdjustHeightToContent();
        }

        /// <summary>显示环境变化后重新测量内边距、底栏与内容高度。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            AdjustHeightToContent();
        }

        private void AdjustHeightToContent()
        {
            if (_outerRoot == null || _contentHost == null || _actionBar == null || IsDisposed || Disposing) return;
            Padding contentPadding = new Padding(ScaleLogical(this, ContentPadding));
            if (_contentHost.Padding != contentPadding) _contentHost.Padding = contentPadding;
            int actionHeight = DialogActionBar.UpdateBarHeight(_outerRoot, _actionBar, this);
            int desired = _fields.GetPreferredSize(new Size(Math.Max(1, _viewport.ClientSize.Width), 0)).Height
                + _fields.Margin.Vertical
                + _contentHost.Padding.Vertical
                + 1
                + actionHeight
                + SizeFromClientSize(Size.Empty).Height;
            Height = Math.Min(DisplayWorkingArea.Height - 16, Math.Max(MinimumSize.Height, desired));
        }

        /// <summary>候选被选中后填入输入框并聚焦，不自动确定。SQL 文件名补 .sql 并仅选中主干。</summary>
        private void SuggestionChosen(object sender, string name)
        {
            if (_aiKind == AiNameTargetKind.SqlFile)
            {
                _valueTextBox.Text = name + ".sql";
                _valueTextBox.Focus();
                _valueTextBox.Select(0, name.Length);
                return;
            }
            _valueTextBox.Text = name;
            _valueTextBox.Focus();
            _valueTextBox.SelectAll();
        }

        /// <summary>关闭时立即取消在途的建议请求。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_aiBar != null) _aiBar.CancelPending();
            base.OnFormClosing(e);
        }

        /// <summary>获取用户确认后的输入值。</summary>
        public string Value => _valueTextBox.Text.Trim();

        private bool[] CheckedValues
        {
            get
            {
                bool[] values = new bool[_checkBoxes.Length];
                for (int index = 0; index < _checkBoxes.Length; index++)
                    values[index] = _checkBoxes[index].Checked;
                return values;
            }
        }

        /// <summary>显示文本输入弹窗并输出用户确认后的非空值。</summary>
        /// <param name="owner">所属窗口。</param>
        /// <param name="title">窗口标题。</param>
        /// <param name="label">输入框标签。</param>
        /// <param name="initialValue">输入框初始值。</param>
        /// <param name="value">用户确认的输入值；取消时保持原值。</param>
        /// <returns>用户确认且输入非空时为 <see langword="true"/>。</returns>
        public static bool TryShow(
            IWin32Window owner,
            string title,
            string label,
            string initialValue,
            out string value,
            AiNameSuggestionRequest aiSuggestions = null)
        {
            bool[] ignored;
            return TryShow(owner, title, label, initialValue, new string[0], new bool[0], null, out value, out ignored, aiSuggestions);
        }

        /// <summary>显示带可选附加勾选和业务校验的文本输入弹窗。</summary>
        /// <param name="owner">所属窗口。</param>
        /// <param name="title">窗口标题。</param>
        /// <param name="label">输入框标签。</param>
        /// <param name="initialValue">输入框初始值。</param>
        /// <param name="checkText">附加勾选的文字。为空时不显示勾选框。</param>
        /// <param name="validate">确认前的校验。返回空表示通过，否则返回要提示的说明。</param>
        /// <param name="value">用户确认的输入值；取消时保持原值。</param>
        /// <param name="check">用户是否勾选附加项。取消时为 false。</param>
        /// <returns>用户确认且校验通过时为 <see langword="true"/>。</returns>
        public static bool TryShow(
            IWin32Window owner,
            string title,
            string label,
            string initialValue,
            string checkText,
            Func<string, string> validate,
            out string value,
            out bool check)
        {
            bool[] checks;
            bool shown = TryShow(
                owner,
                title,
                label,
                initialValue,
                string.IsNullOrEmpty(checkText) ? new string[0] : new[] { checkText },
                string.IsNullOrEmpty(checkText) ? new bool[0] : new[] { false },
                validate,
                out value,
                out checks);
            check = checks.Length > 0 && checks[0];
            return shown;
        }

        /// <summary>显示文本输入与多个选项，并输出用户确认后的选项值。</summary>
        /// <param name="owner">所属窗口。</param>
        /// <param name="title">窗口标题。</param>
        /// <param name="label">输入框标签。</param>
        /// <param name="initialValue">输入框初始值。</param>
        /// <param name="checkTexts">各选项的显示文字。</param>
        /// <param name="defaultChecks">各选项的默认状态。</param>
        /// <param name="validate">确认前的输入校验。</param>
        /// <param name="value">用户确认的输入值；取消时保持初始值。</param>
        /// <param name="checks">用户确认的选项状态；取消时为 false。</param>
        /// <param name="aiSuggestions">可选的 AI 命名建议上下文。</param>
        /// <param name="checkSectionTitle">选项区域标题；为空时显示默认「选项」。</param>
        /// <returns>用户确认、输入非空且校验通过时为 true。</returns>
        public static bool TryShow(
            IWin32Window owner,
            string title,
            string label,
            string initialValue,
            string[] checkTexts,
            bool[] defaultChecks,
            Func<string, string> validate,
            out string value,
            out bool[] checks,
            AiNameSuggestionRequest aiSuggestions = null,
            string checkSectionTitle = null)
        {
            value = initialValue ?? string.Empty;
            checks = new bool[checkTexts == null ? 0 : checkTexts.Length];
            using (TextPromptDialog dialog = new TextPromptDialog(
                title, label, initialValue, checkTexts, defaultChecks, validate, aiSuggestions, checkSectionTitle))
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                    return false;

                value = dialog.Value;
                checks = dialog.CheckedValues;
                return !string.IsNullOrWhiteSpace(value);
            }
        }

        private void OkButtonClick(object sender, EventArgs e)
        {
            string error = _validate != null
                ? _validate(Value)
                : (string.IsNullOrWhiteSpace(Value) ? "请输入内容。" : null);
            if (error != null)
            {
                MessageDialog.Warn(this, error, Text);
                _valueTextBox.Focus();
                _valueTextBox.SelectAll();
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
