using JinChanChanTool.Services;
using JinChanChanTool.Services.DataServices.Interface;
using JinChanChanTool.Services.Localization;
using JinChanChanTool.Tools;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace JinChanChanTool.Forms
{
    public partial class OutputForm : Form
    {
        // 单例模式
        private static OutputForm _instance = null!;

        public static OutputForm Instance
        {
            get
            {
                if (_instance == null || _instance.IsDisposed)
                {
                    _instance = new OutputForm();
                }
                return _instance;
            }

        }

        // 拖动相关的变量
        private bool IsDragging = false;
        private const int MinWidth = 100; // 最小宽度限制

        private OutputForm()
        {
            InitializeComponent();
            DragHelper.EnableDragForChildren(panel_标题栏);

            //绑定拖动事件
            panel_分割滑块.MouseDown += Panel_Dragging_MouseDown;
            panel_分割滑块.MouseMove += Panel_Dragging_MouseMove;
            panel_分割滑块.MouseUp += Panel_Dragging_MouseUp;
            panel_分割滑块.MouseLeave += Panel_Dragging_MouseLeave;

        }
        public IAutomaticSettingsService _iAutoConfigService = null!;//自动设置数据服务对象
        private IManualSettingsService _iManualSettingsService = null!;//用户应用设置服务对象，用于同步窗口的显示/隐藏状态
        private ILocalizationService _iLocalizationService = null!;
        /// <summary>
        /// 初始化本地化服务
        /// </summary>
        /// <param name="iLocalizationService">本地化服务</param>
        public void InitializeLocalization(ILocalizationService iLocalizationService)
        {
            _iLocalizationService = iLocalizationService;
            ApplyLocalization();
        }

        /// <summary>
        /// 应用本地化文本
        /// </summary>
        private void ApplyLocalization()
        {
            label_标题.Text = _iLocalizationService.Get("OutputForm.标题");
            textBox_错误信息.Text = _iLocalizationService.Get("OutputForm.错误信息前缀");
            textBox_输出信息.Text = _iLocalizationService.Get("OutputForm.输出信息前缀");
        }

        /// <summary>
        /// 初始化配置服务
        /// </summary>
        /// <param name="iAutoConfigService">自动配置服务</param>
        /// <param name="iManualSettingsService">用户应用设置服务，隐藏窗口时需要回写 IsUseOutputForm</param>
        public void InitializeObject(IAutomaticSettingsService iAutoConfigService, IManualSettingsService iManualSettingsService)
        {
            _iAutoConfigService = iAutoConfigService;
            _iManualSettingsService = iManualSettingsService;
        }

        #region 显示与隐藏
        /// <summary>
        /// 显示输出窗口。
        /// </summary>
        /// <remarks>
        /// 本窗口无边框且不在任务栏显示，一旦停在最小化状态，系统会把它收缩成贴在屏幕
        /// 左下角的图标条（约 160x28），而 Show() 与 Visible 都不会重置 WindowState，
        /// 窗口会永久不可见，因此这里显式把 WindowState 归一化。
        /// 顺序不能颠倒：隐藏状态下设置 WindowState 不会真正还原窗口（见方法内注释）。
        /// </remarks>
        public void ShowOutputForm()
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            if (!Visible)
            {
                Show();
            }

            // 先显示再归一化：窗口处于隐藏状态时设置 WindowState 只会更新托管字段，
            // 不会真正调用 ShowWindow(SW_RESTORE)，系统侧仍然停在最小化；
            // 显示之后 WinForms 会重新同步系统的真实状态，此时设置才能还原到正常尺寸。
            if (WindowState != FormWindowState.Normal)
            {
                WindowState = FormWindowState.Normal;
            }
        }

        /// <summary>
        /// 隐藏输出窗口，并同步设置中的“启用输出面板”状态。
        /// </summary>
        /// <remarks>
        /// 本窗口无边框且不在任务栏显示，最小化后既没有任务栏按钮也没有标题栏可以还原，
        /// 只能重启程序，因此“最小化”统一按“隐藏”处理。
        /// 同步 IsUseOutputForm 是为了让快捷键下一次按下即可重新呼出窗口，而不需要按两次。
        /// </remarks>
        public void HideOutputForm()
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            try
            {
                if (_iManualSettingsService != null && _iManualSettingsService.CurrentConfig.IsUseOutputForm)
                {
                    _iManualSettingsService.CurrentConfig.IsUseOutputForm = false;
                    // Save 会触发 MainForm 的配置保存回调，由它把本窗口设为不可见
                    _iManualSettingsService.Save(false);
                }
            }
            catch (Exception ex)
            {
                // 同步配置失败不能导致窗口无法隐藏
                Debug.WriteLine($"[OutputForm] 同步输出窗口隐藏状态失败：{ex.Message}");
                LogTool.Log($"[OutputForm] 同步输出窗口隐藏状态失败：{ex.Message}");
            }

            // 配置未发生变化时不会触发保存回调，这里兜底隐藏一次
            Hide();
        }
        #endregion

        /// <summary>
        /// 向错误信息文本框中写入错误信息
        /// </summary>
        /// <param name="message"></param>
        public void WriteErrorMessage(string message)
        {
            // 同步输出到Debug窗口
            Debug.Write($"[ERROR] {message}");
            // 同步输出到日志文件
            LogTool.Log($"[ERROR] {message}");

            AppendTextSafely(textBox_错误信息, message);
        }

        /// <summary>
        /// 向错误信息文本框中写入错误信息（自动换行）
        /// </summary>
        /// <param name="message"></param>
        public void WriteLineErrorMessage(string message)
        {
            // 同步输出到Debug窗口
            Debug.WriteLine($"[ERROR] {message}");
            // 同步输出到日志文件
            LogTool.Log($"[ERROR] {message}");

            AppendTextSafely(textBox_错误信息, message + "\r\n");
        }

        /// <summary>
        /// 向输出信息文本框中写入输出信息
        /// </summary>
        /// <param name="message"></param>
        public void WriteOutputMessage(string message)
        {
            // 同步输出到Debug窗口
            Debug.Write(message);
            // 同步输出到日志文件
            LogTool.Log(message);

            AppendTextSafely(textBox_输出信息, message);
        }

        /// <summary>
        /// 向输出信息文本框中写入输出信息（自动换行）
        /// </summary>
        /// <param name="message"></param>
        public void WriteLineOutputMessage(string message)
        {
            // 同步输出到Debug窗口
            Debug.WriteLine(message);
            // 同步输出到日志文件
            LogTool.Log(message);

            AppendTextSafely(textBox_输出信息, message + "\r\n");
        }

        /// <summary>
        /// 安全地向文本框追加文本。
        /// 输出窗口可能已被用户隐藏或随程序关闭而释放，而调用方是后台 OCR 线程，
        /// 因此必须先确认句柄有效，再决定直接追加还是封送到 UI 线程。
        /// </summary>
        /// <param name="textBox">目标文本框</param>
        /// <param name="text">要追加的文本</param>
        private void AppendTextSafely(TextBox textBox, string text)
        {
            if (IsDisposed || Disposing || textBox.IsDisposed || !textBox.IsHandleCreated)
            {
                // 窗口已释放时静默丢弃输出，日志已在调用前写入文件。
                return;
            }

            try
            {
                if (textBox.InvokeRequired)
                {
                    textBox.BeginInvoke((MethodInvoker)(() => AppendTextSafely(textBox, text)));
                }
                else
                {
                    textBox.AppendText(text);
                }
            }
            catch (ObjectDisposedException)
            {
                // 窗口在判断与调用之间被释放，忽略本次输出。
            }
            catch (InvalidOperationException)
            {
                // 句柄已失效（例如窗口正在销毁），忽略本次输出。
            }
        }

        /// <summary>
        /// 鼠标按下时开始拖动
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Panel_Dragging_MouseDown(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                IsDragging = true;                     
                panel_分割滑块.Capture = true;
            }
        }

        /// <summary>
        /// 鼠标移动时调整两个TextBox的宽度
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Panel_Dragging_MouseMove(object? sender, MouseEventArgs e)
        {
            if (IsDragging)
            {
                int OffsetX = e.X;
                int NewDraggingBarLeft = panel_分割滑块.Left + OffsetX;
                int NewErrorMessageTextBoxWidth = textBox_错误信息.Width + OffsetX;
                int NewOutputTextBoxWidth = textBox_输出信息.Width - OffsetX;
                int NewOutputTextBoxLeft = textBox_输出信息.Left + OffsetX;
                if (NewErrorMessageTextBoxWidth < MinWidth || NewOutputTextBoxWidth < MinWidth)
                {
                    // 达到最小宽度，停止调整
                    return;
                }
                panel_分割滑块.Left = NewDraggingBarLeft;
                textBox_错误信息.Width = NewErrorMessageTextBoxWidth;
                if (OffsetX >= 0)
                {
                    textBox_输出信息.Width = NewOutputTextBoxWidth;
                    textBox_输出信息.Left = NewOutputTextBoxLeft;
                }
                else
                {
                    textBox_输出信息.Left = NewOutputTextBoxLeft;
                    textBox_输出信息.Width = NewOutputTextBoxWidth;
                }
                
            }
        }

        /// <summary>
        /// 鼠标松开时停止拖动
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Panel_Dragging_MouseUp(object? sender, MouseEventArgs e)
        {
            IsDragging = false;
            panel_分割滑块.Capture = false;
        }

        /// <summary>
        /// 鼠标离开拖动区域时停止拖动
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Panel_Dragging_MouseLeave(object? sender, EventArgs e)
        {
            // 鼠标离开时停止拖动
            if (IsDragging)
            {
                IsDragging = false;
                panel_分割滑块.Capture = false;
            }
        }

        #region 圆角实现
        /// <summary>
        /// 在窗口句柄创建后应用圆角效果
        /// </summary>
        /// <param name="e"></param>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            // 应用 GDI Region 圆角效果（支持 Windows 10 和 Windows 11）
            RoundedCornerHelper.Apply(this);
        }

        /// <summary>
        /// 窗口大小改变时重新应用圆角
        /// </summary>
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);

            // 调整大小时重新创建圆角区域
            RoundedCornerHelper.Apply(this);
        }

        /// <summary>
        /// 窗口可见性改变时重新应用圆角
        /// </summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);

            // 隐藏再显示不一定触发 OnResize，这里按当前尺寸重建圆角区域，
            // 避免窗口被上一次的裁剪区域限制成一条细线。
            RoundedCornerHelper.Apply(this);
        }
        #endregion

        #region 标题栏按钮事件
        private void button_最小化_Click(object? sender, EventArgs e)
        {
            // 本窗口无边框且不在任务栏显示：一旦最小化，系统会把它收缩成贴在屏幕
            // 左下角的 160x28 图标条，既没有任务栏按钮也没有标题栏可以还原，
            // 而 Show()/Visible 都不会重置 WindowState，只能重启程序。
            // 因此这里的“最小化”按“隐藏”处理，隐藏后可用快捷键或设置里的开关重新呼出。
            HideOutputForm();
        }
        #endregion

        #region 位置保存与读取

        /// <summary>
        /// Windows消息常量 - 窗口移动或大小调整结束
        /// </summary>
        private const int WM_EXITSIZEMOVE = 0x0232;

        /// <summary>
        /// 重写窗口过程以监听拖动结束消息
        /// </summary>
        /// <param name="m">Windows消息</param>
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            // 监听窗口移动结束消息
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                // 拖动结束,保存位置
                SaveFormLocation();
            }
        }

        /// <summary>
        /// 拖动结束时保存窗口位置到配置服务
        /// </summary>
        private void SaveFormLocation()
        {
            //Debug.WriteLine($"StatusOverlayForm - 保存位置: {this.Location}");
            try
            {
                if (_iAutoConfigService != null)
                {
                    _iAutoConfigService.CurrentConfig.OutputFormLocation = this.Location;
                    _iAutoConfigService.Save();

                }
                else
                {

                }
            }
            catch (Exception ex)
            {
                // 保存窗口位置失败不阻断交互，但需留痕
                Debug.WriteLine($"[OutputForm] 保存窗口位置失败：{ex.Message}");
                LogTool.Log($"[OutputForm] 保存窗口位置失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 显示窗体时应用保存的位置
        /// </summary>
        /// <param name="e"></param>
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                this.StartPosition = FormStartPosition.Manual;
                if (_iAutoConfigService.CurrentConfig.OutputFormLocation.X == -1 && _iAutoConfigService.CurrentConfig.OutputFormLocation.Y == -1)
                {
                    var screen = ScreenHelper.GetPrimaryScreenBounds();
                    this.Location = new Point(
                        screen.Left + screen.Width / 2 - this.Width / 2 /*- 10*/,
                        screen.Top  /*+ 10*/
                    );
                    return;
                }
                // 确保坐标在屏幕范围内
                if (Screen.AllScreens.Any(s => s.Bounds.Contains(_iAutoConfigService.CurrentConfig.OutputFormLocation)))
                {
                    this.Location = _iAutoConfigService.CurrentConfig.OutputFormLocation;
                }
                else
                {
                    var screen = ScreenHelper.GetPrimaryScreenBounds();
                    this.Location = new Point(
                        screen.Left + screen.Width / 2 - this.Width / 2 /*- 10*/,
                        screen.Top  /*+ 10*/
                    );
                }
            }
            catch
            {
                var screen = ScreenHelper.GetPrimaryScreenBounds();
                this.Location = new Point(
                    screen.Left + screen.Width / 2 - this.Width / 2 /*- 10*/,
                    screen.Top  /*+ 10*/
                );
            }
        }
        #endregion
    }
}
