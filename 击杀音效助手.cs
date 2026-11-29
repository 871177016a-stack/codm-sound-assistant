#if STARTUP_HOST
using System;
using System.IO;
using System.Reflection;

static class StartupHost
{
    [STAThread]
    static void Main()
    {
        string directory=AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            // Load the current build in the logon process instead of requesting elevation.
            Environment.CurrentDirectory=directory;
            var app=Assembly.LoadFrom(Path.Combine(directory,"击杀音效助手.exe"));
            app.EntryPoint.Invoke(null,new object[]{new[]{"--windows-startup"}});
        }
        catch(Exception failure)
        {
            try { File.WriteAllText(Path.Combine(directory,"开机启动错误.txt"),failure.ToString()); }
            catch(IOException) {}
            catch(UnauthorizedAccessException) {}
        }
    }
}

#else
/* ============================================================ * CODM 击杀音效助手 v1 界面与壁纸版  （仅击杀栏判定 · 防重复） * * 【判定原理】只看击杀栏（左侧），最多同时3行，**最新击杀在最上面，旧的整体往下顶**： *    槽1 (y492-546) ← 最新 *    槽2 (y547-596) *    槽3 (y597-652) ← 最旧（满了以后再来的击杀会把它顶掉） *    每行最左边的名字 = 击杀者： *        金色 = 我击杀   → 该槽位记为"金" *        蓝色 = 队友击杀 → 记为"蓝" *        红色 = 敌人击杀 → 记为"红" *    你被打死时，你的金色名字在行的右半部分，左区看不到金色 → 不计入 * * 【触发条件】二选一（同一帧只触发一次）： *    ① 金色槽位数量增加（0→1、1→2、2→3）= 顶部插入了我的新击杀 *    ② 金色槽位图案 = 上一帧整体下移一格 + 顶部为金色 *       （用于"列表已满、我的两条击杀都在屏幕上时再击杀"的情况： *         此时金色总数不变 2→2，但图案从"金@1,金@3"变成"金@1,金@2"，②能正确识别） *    槽位保持金色（停留5秒）不会重复触发 ✅ * * 安全：不注入游戏、不读内存、不改游戏文件、不模拟任何键鼠操作 * ============================================================ */using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
partial class KillSoundApp : Form{
    
[DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    
[DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    
[DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    /* ★ v7.5 判断前台程序是不是全屏（只用来给"独占全屏下框看不见"的提示，不参与任何检测） */
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    /* ★ v7.7 扩展键（方向键/小键盘等）在 Raw Input 里 VKey 会是 0xFF，必须用扫描码换算回来 */
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    
[DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);
    
[DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int mciSendString(string cmd, StringBuilder ret, int retLen, IntPtr hwnd);
    
/* v5.6：把系统定时器精度提到 1ms —— 否则 Thread.Sleep(6) 实际会睡 15ms，界面 Timer 也一样，
 * 那样"6ms 节拍"就是假的。这一句是所有低延迟的前提。 */
[DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
    
const uint SND_ASYNC = 0x0001, SND_FILENAME = 0x00020000, SND_NODEFAULT = 0x00000002, SND_MEMORY = 0x00000004;
    
const int MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, WM_HOTKEY = 0x0312;
    /* ===== 击杀栏区域与3个槽位（2560x1440 物理像素，实测校准）=====     * 击杀栏最多同时3行；最新击杀在最上面，旧的整体往下顶。     * 行位置可用 config.ini 的 行1Y/行2Y/行3Y/行高 微调（无需重新编译）。     */
    /* ==================== 判断"我击杀"的三个条件 ====================     * 1) 颜色：只有"被漂白的淡金"才算我的名字（红字/粉橙描边一律排除）     *      淡金 (247,233,133)：红绿都高且非常接近(红-绿≤30)，蓝中等     *      红色/粉橙描边 (255,215,155)：红-绿=40 以上，被排除     * 2) 总金色像素够多（整行范围）     * 3) 【关键】金色必须出现在这一行的"最左边名字区"里     *      我击杀别人时：格式 = [我金色名字] 击杀 [枪] [被杀者]     *                    → 金色紧贴行首（实测 x44 起）     *      我被别人击杀时：格式 = [敌人红名字] 击杀 [枪] [我金色名字]     *                    → 金色在右侧，行首只有红字     *      所以只看行首那一条 x36~92 的金色，就能区分"我杀人"和"我被杀"     */
    int NAME_ZONE_W = 56;
                   // 行首"名字区"宽度（像素，从 左区X 起算）
    int LEFT_GOLD_ENTER = 45;
               // 名字区内金币像素达到它，才认这是"击杀者名字"
    int LEFT_GOLD_EXIT = 15;
                // 低于它算离开（滞回）
    /* ================================================================ */
    /* 战场破甲：在校准框内识别新版蓝色裂甲。 */
    bool iconEnabled = true;
    
string iconSound = "";                                  // 破甲音效：只由 config.ini / 界面决定
    
    int ICON_GONE_MS = 800;
    int iconRoiX = 1300, iconRoiY = 700, iconRoiW = 260, iconRoiH = 260;   // 图标常出现的小区域
    int ICON_MIN_GAP_MS = 1500;
             // 两次图标提示之间的最小间隔
    /* ========================================================= */

    // BR deployment countdown BGM.
    bool icon2Enabled = true;
    string icon2Sound = "";
    const int CountdownScanMs=60;
    int ICON2_MIN_GAP_MS=3000;
    readonly CountdownOneDetector countdownDetector=new CountdownOneDetector();
    readonly BattleCountdownClock countdownClock=new BattleCountdownClock();
    readonly System.Diagnostics.Stopwatch countdownTime=System.Diagnostics.Stopwatch.StartNew();
    Bitmap icon2Buf; Graphics icon2G;
    long lastCountdownScan=-CountdownScanMs;
    bool icon2Present;
    int icon2Count;
    double lastIcon2Score;
    string icon2Alias = "";

    /* ==================== ★ v7.0 阵亡回放死亡判定（仅多人模式）====================
     * 旧方式（击杀栏"左半红字+右半金"）是间接推断，总有误判/漏判的可能。
     * 新方式直接认画面：你被击杀后游戏会进入【阵亡回放】，左上角出现四个白色大字「阵亡回放」，
     * 位置固定（实测 2560x1440 下约 x56..416 y40..150，三张不同地图的截图完全一致）。
     * 识别方式与"图标2"同款：模板笔画点匹配 —— 只看"模板里白色笔画的位置"在当前画面是不是白色，
     * 完全不看背景，所以雾天/白云这类亮背景不会凑出同样的字形，不会误判。
     * 判定成立 → 走原有 OnMyDeath()：停三杀 BGM、停终极技能音频、这一条命人头清零。
     * 使命战场模式完全不参与（gameMode!=0 直接返回；战场本来就没有死亡判定）。
     * 旧的击杀栏死亡推断保留为可选项（config: 击杀栏死亡判定=1），默认关闭。 */
    bool deathReplayEnabled = true;
    string deathReplayTemplateFile = "阵亡回放模板.png";
    int deathReplayX = 56, deathReplayY = 40, deathReplayW = 360, deathReplayH = 110;   // 「阵亡回放」标题所在的小框
    double DEATH_REPLAY_MIN = 0.72;      // 标题笔画命中率阈值
    int DEATH_REPLAY_CONFIRM = 2;        // 连续确认次数（防一闪而过）
    int DEATH_REPLAY_GAP = 2500;         // 两次死亡判定的最小间隔(ms)
    int DEATH_REPLAY_SCAN_MS = 200;      // 扫描节拍(ms)：回放是秒级事件，200 足够
    bool killbarDeathEnabled = false;    // 旧的击杀栏死亡判定(v6.9.4)：默认关，想两层保险就开
    Bitmap deathReplayBuf; Graphics deathReplayG;
    int[] deathPtX = new int[0], deathPtY = new int[0];
    int deathTplW = 0, deathTplH = 0, deathMarkPx = 0;
    bool deathReady = false, deathPresent = false;
    int deathHitStreak = 0, lastDeathScan = 0, lastDeathReplayAt = 0, lastDeathScoreLog = 0;
    double lastDeathScore = 0;

    /* ==================== 游戏模式（多人 / 使命战场 二选一，互不影响）====================     * 0 = 多人模式：只做击杀栏判定     * 1 = 使命战场：击杀栏判定(用战场自己的一套框) + 破甲图标提示     * 两套框分别保存，切换模式各用各的，互不干扰     */
    int slotCount = 3;
    int mpSlotCount = 3, brSlotCount = 2;
    int mpSampleMs = 10, brSampleMs = 15;       // 采样间隔(ms)：多人10更快（v5.5），战场15
    int mpEnterConfirm = 2, brEnterConfirm = 3;  // 进入确认帧数：多人2更快，战场3
    int mpTriggerCd = 500, brTriggerCd = 500;    // 触发冷却(ms)
    int lastTopMost = 0;
    volatile int gameMode = 0;
                                   // 0=多人 1=使命战场
    readonly int[] mpSlotY = new int[3] { 511, 556, 602 };
    
int mpRowH = 34, mpFeedX = 36, mpFeedW = 300;
    
readonly int[] brSlotY = new int[3] { 364, 404, 444 };   // ★ v9.2 战场默认框 = 2560x1440 实测校准值（以前误用多人那套 511/556/602，纯净版没 config 时战场框会落在黑区域）
    int brRowH = 32, brFeedX = 42, brFeedW = 503;
    /* ================================================================ */
    int FEED_X = 36, FEED_W = 300;
              // 左区：击杀者名字所在（当前模式生效值）
    int[] slotY = new int[3] { 511, 556, 602 }; // 三行文字的上边界：槽1=最新，槽3=最旧
    int ROW_H = 34;
                             // 每行检测高度
    int GOLD_ENTER = 250;
                   // 槽位进入"金色"的像素阈值
    int GOLD_EXIT = 120;
                    // 滞回：低于此值才算离开
    int ENTER_CONFIRM = 3;
                  // 连续几帧达标才算"进入金色"（20ms/帧 → 60ms）
    const int EXIT_CONFIRM = 1;   // 金色"消失"必须立刻生效（v3.13：原来是2帧≈30ms，
                                  // 这30ms里上一行的金色标记还在，会把"我的行被顶下去"误看成"金色行数+1"→ 误响）
    /* 顶部那一行必须"真有一整行金色"，才算我的新击杀（防列表滚动/零散金色小点被当成击杀行）：
     *   ① 顶部金像素 >= GOLD_EXIT（不是滞回残留）
     *   ② 金色横向跨度 >= 120px（真实一整行约190px宽；实测误判那次只有 84px）*/
    const int MIN_GOLD_SPAN = 120;
    /* "移位型"信号（顶部原本就是金、下面某个槽位新变金）时，顶部那一行的金色必须比它下面那些金行更亮。
     * 道理：越往上越新，最新那一行最亮；如果顶部反而比下面暗，说明顶部是"正在滑走的残影"。
     * 实战实测（你的对局日志）：
     *    真击杀：顶部 1056~1340，下面 390~524   → 顶部明显更亮 ✔
     *    误判  ：顶部 0 / 8 / 188，下面 484~564 → 顶部更暗 ✗（其实是别人的击杀把我的行顶下去，列表在滚动）
     *   用相对比较而不是固定数值，换成别的分辨率/亮度也依然成立。*/
    const double SHIFT_TOP_RATIO = 0.9;
             // "离开金色"确认帧数：固定 2 帧（40ms）
                                            // 必须比 ENTER_CONFIRM 小！否则"我这条金色行消失"会滞留，
                                            // 期间新一行金色出现就被算成"金槽数增加"→ 被敌人击杀也响
    const int EMPTY_CONFIRM = 2;
            // （保留）
    int TRIGGER_CD = 500;              // 触发冷却(ms)
             // 触发冷却(ms)
    int SAMPLE_MS = 20, A_ROW = 400;
    
string killSound = "", multiSound = "", outDir = "", cfgPath = "";
    /* ★ v9.2 调试图片总开关：倒地行/击杀截图/阵亡回放/终极技能诊断图等一律算"调试输出"，
       默认【关】（纯净发行版不留垃圾文件）。自己机器要排查 bug 时在 config.ini 里加 保存调试图片=1。
       校准截图、终极技能参考模板这类【功能必需】的存图不受它管，永远可用。 */
    bool saveDebugImgs = false;
    string mpKillSound = "", brKillSound = "", brMultiSound = "";
    string knockSound = ""; int knockVol = 100;      // ★ v8.0 战场"击倒"音效（原来的战场连杀音效位置换成它）   // 多人/战场各自一套音效
    /* ★ v5.0 每个音效位一个音量（0~100）；killVol/multiVol 是"当前模式生效的那两个" */
    int mpKillVol = 100, brKillVol = 100, brMultiVol = 100, iconVol = 100, icon2Vol = 100;
    int killVol = 100, multiVol = 100;
    bool methodSyncing = false;
    bool calibSyncedOnce = false;   // 首次把配置同步到界面之后才允许界面回写
    Timer markerTimer;              // ★ v5.5 红叉专用快节拍（和击杀栏分开，互不拖慢）
    int MARK_SAMPLE_MS = 6;         // 红叉采样间隔(ms)：抓屏本身固定约 7ms，所以 6~8 已经是物理上限
    int lastPlayPeak = -1;          // 上一次播放的采样峰值（0~32767），用来证明音量生效
    
bool soundEnabled = true;
    
readonly List<string> mciAliases = new List<string>();
    
readonly List<int> mciTimes = new List<int>();
    
volatile bool enabled = true; bool testMode = false, playTest = false;
    Timer timer;
    NotifyIcon tray;
    OverlayForm overlay;
    // 槽位状态
    readonly bool[] slotGold = new bool[3];
    
readonly int[] slotEmptyFrames = new int[3];
    
readonly int[] slotEnterFrames = new int[3];
    
readonly int[] slotExitFrames = new int[3];
    
readonly int[] slotNonGoldFrames = new int[3];   // 该槽位连续非金帧数（用于"武装"判定）
    int armFrames = 15;
                              // 需要连续非金多少帧才允许再次触发（默认 300ms）
    int ARM_MS = 200;                          // ★ v6.8 默认 200：挡住"同一行金色反复闪烁"造成的重复击杀（实测 55→1），又不漏快速连杀
    
int lastCoolLog = 0, lastCoolLog2 = 0, lastCoolLog3 = 0, lastPatLog = 0;
    // 图标识别状态
    Bitmap iconBuf; 
Graphics iconG;
    
Bitmap iconBufRoi; 
Graphics iconGRoi;
    
Graphics feedG, diagG;
    int[] iconCell;
    int[] iconPtX = new int[0], iconPtY = new int[0];
    
int iconTplW = 0, iconTplH = 0, iconInkPx = 0;
    
bool iconPresent = false;
    
int lastIconScan = 0, lastIconPlay = 0, lastIconLog = 0, lastIconFull = 0, lastIconDbg = 0;
    int lastIconGapLog = 0;                                  // ★ v7.3 "因最小间隔没播"提示的节流
    
bool iconAbsentLogged = false;
    
int lastIconSeenFast = 0, lastIconSeenFull = 0;
                        // 两条扫描路径各自"最后看到"的时间
    Rectangle iconSpot = Rectangle.Empty;
                                 // 自动记住的图标出现位置
    int iconBandNext = 0;            // ★ v7.4 分条轮扫：下一根要扫的横带编号（转一圈＝整个游戏窗口都扫过一遍）
    readonly object iconScanLock = new object();   // ★ v7.6 图标识别互斥（图标线程 / 校准截图 共用缓冲图）
    const int ICON_BAND_H = 160;     // 每一根横带的高度（比图标本身高得多，图标不会被切开）
    const int ICON_BAND_STEP = 90;   // 两根横带之间往下挪多少（小于带高 → 相邻带互相重叠，绝不漏掉边界上的图标）
    IconBoxForm iconBox;
    IconBoxForm icon2Box;
    IconBoxForm markBox;      // ★ v4.0 准星击杀标记框（青色，用来核对框住的位置）
    /* ★ v7.5 校准截图（独占全屏唯一能"看见框"的办法）：抓一张画面，把此刻所有的框画在图上 */
    Bitmap calibBuf; Graphics calibG;
    int calibShotCount = 0;
    ShotForm shotForm;
    int fullscreenHintAt = 0;   // 独占全屏的提示每次运行只说一次
    bool nudgeIconBox = false;  // ★ v7.6 微调目标：true = 方向键调【破甲图标框】，false = 调【击杀栏框】
    
int iconTriggerCount = 0;
    
double lastIconScore = 0;
    
int lastIconPosX = 0, lastIconPosY = 0;
    
double lastIconScanMs = 0, iconScanMsSum = 0; 
int iconScanMsCount = 0;
    /* 把金色图案(0~7)显示成 G-G 这种好看的形式（G=金, -=非金；顺序=上→下） */
    string ToPat(int p)
    {
        
return ((p & 4) != 0 ? "G" : "-") + ((p & 2) != 0 ? "G" : "-") + ((p & 1) != 0 ? "G" : "-");
    
}
    /* 某槽位金色像素的 x 范围（相对左区起点），便于核对"金色到底出现在行首还是行尾" */
    string XRange(int i)
    {
        
if (slotGoldMaxX[i] < 0) return "[无]";
        
return "[" + (FEED_X + slotGoldMinX[i]) + "-" + (FEED_X + slotGoldMaxX[i]) + "]";
    
}
    
readonly int[] slotGoldPx = new int[3];
    
readonly int[] slotBluePx = new int[3];
    
readonly int[] slotRedPx = new int[3];
    
readonly int[] slotLeftGoldPx = new int[3];
    readonly int[] slotRightGoldPx = new int[3];      // ★ v6.9.4 框内右半的金色像素（你被击杀时你的金名在右边）
    readonly int[] slotLeftRedPx = new int[3];        // ★ v6.9.4 框内左半的红字像素（你被击杀时敌人的红名在左边）
      // 行首名字区内的金色（判定用）
    readonly int[] slotGoldMinX = new int[3];
        // 金色像素最小 x（用于日志核对）
    readonly int[] slotGoldMaxX = new int[3];
    
readonly bool[] slotOccupied = new bool[3];
    
int goldSlotsPrev = 0, patPrev = 0;
    
int lastTrigger = -99999;
    
int killCount = 0, triggerBySignal = 0, frameCount = 0;
    
int maxGoldSlots = 0;
    
double meanFeed = 0, lastAvgMs = 0, frameMsSum = 0;
    int blackWarnAt = 0;                       // ★ v6.8.2 "抓到全黑画面（独占全屏）"提醒的节流
int lastCapMs = 0, lastScanMs = 0, lastDiagMs = 0;   // v5.5 诊断：本帧抓屏 / 本帧扫描 / 本帧自诊断各花了多久
    readonly System.Diagnostics.Stopwatch tickSw = new System.Diagnostics.Stopwatch();
    
int frameMsCount = 0;
    
string lastReason = "-";
    
string slotDesc = "";
    int[] rowHist = new int[300], blueHist = new int[300], redHist = new int[300];
    
readonly StringBuilder logBuf = new StringBuilder();
    DateTime lastLogFlush = DateTime.Now, started = DateTime.Now;
    DateTime tickStart = DateTime.Now;   // 本帧开始时刻（用于统计每帧耗时）
    
Bitmap feedBuf = null;
    // 界面
    Label lblRun, lblStat, lblSlots, lblLast, lblBtm;
    TextBox txtKill;
    
NumericUpDown numSample;
    
CheckBox chkOverlay, chkSound, chkBox, chkIcon;
    CheckBox chkBoxBR;                       // ★ v7.4 战场页也放一个"显示检测框"（和多人页那个是同一个开关，两边状态自动一致）
    CheckBox chkIconNudge;                   // ★ v7.6 微调目标：方向键调破甲图标框 还是 击杀栏框
    Label lblNudgeNow;                       // ★ v7.9c "方向键现在调：XX"
    CheckBox chkIcon2; TextBox txtIcon2; Label lblIcon2;
    

    RadioButton radMark, radFeed, radBoth;   // ★ v4.0 判定方式（准星击杀标记 / 击杀栏 / 两者）
    /* ★ v5.6 三杀 BGM 的界面控件 */
    TextBox txtBgm;
    CheckBox chkBgm, chkBgmLoop, chkBgmPauseAuto;
    NumericUpDown numBgmSec, numBgmNeed;
    Button btnBgmPause;
    Label lblVolBgm;
    TextBox txtIcon;
    
Label lblIcon;
    
Button btnToggle;
    
NumericUpDown numFeedX, numFeedW, numRowH;
    
NumericUpDown numIconX, numIconY, numIconW, numIconH;
    NumericUpDown[] numRowY = new NumericUpDown[3];
    BoxForm boxForm;
    
bool calibLock = false;
    bool uiBuilding = false;
    readonly List<NumericUpDown> calibNums = new List<NumericUpDown>();
    bool calibReady = false;      // 首次把配置同步到界面之后才允许界面回写
    
public bool showBoxOnStart = false;
    
public string startupArgs = "";
    
int lastUiPaint = 0;
    
string hotkeyFail = "";
    
int boxShownAt = 0, lastCalibTouch = 0;

    /* ===== 外部改 config.ini 自动生效（解决"换了音效还是老音效"）=====
     * 以前：程序一有动作就把内存里的旧值整份写回 config.ini，
     *       你直接改文件换的音效会被瞬间覆盖，所以永远是老音效。
     * 现在：每 0.7 秒看一次文件；只要不是本程序写的，就重新载入并立即生效，绝不覆盖你的改动。
     */
    DateTime cfgWriteTime = DateTime.MinValue;
    long cfgWriteLen = -1;
    bool cfgReloading = false;
    bool soundBoxSyncing = false;   // 界面正在把配置写进输入框：这期间的 TextChanged 不算"用户换音效"
    Timer cfgWatch;
    int cfgReloadCount = 0;
    string soundTitleCache = "";
    
public KillSoundApp()
    {
        cfgPath = Path.Combine(Application.StartupPath, "config.ini");
        outDir = Path.Combine(Application.StartupPath, "运行记录");
        Directory.CreateDirectory(outDir);
        sightEvidence=new SightEvidence(outDir,Log);
        // ★ v6.0 终极技能：27 个技能位的默认值（先给默认，再让 config.ini 覆盖）
        for (int ui = 1; ui <= ULT_MAX; ui++)
        {
            ultVoiceVol[ui] = 100; ultMusicVol[ui] = 80; ultLoop[ui] = 1; ultUse[ui] = 1;
            ultName[ui] = ""; ultVoice[ui] = ""; ultMusic[ui] = "";   // 数组元素默认是 null，必须给空串
        }
        LoadConfig();
        LoadCalibration();
        
// 不自动塞任何默认音效：各模式音效一律以 config.ini / 界面设置为准
        
if (string.IsNullOrEmpty(multiSound)) multiSound = killSound;
        
        try { ReloadUltRefs(); } catch { }
// 破甲音效同样不塞默认值
        WriteConfig();
        BuildUI();
        SetupTray();
        LoadDeathReplayTemplate();
        BattleWarmSounds();   // preload short WAVs before combat
        // ★ v7.0 阵亡回放死亡判定（仅多人模式）
        timer = new Timer();
        timer.Interval = Math.Max(3, MARK_SAMPLE_MS);   // ★ v5.6：界面这一侧只负责"消费新帧"，跟着检测节拍走
        timer.Tick += OnTick;
        timer.Start();
        try { timeBeginPeriod(1); } catch { }          // 提高系统定时精度（否则 Sleep/Timer 都是 15ms 一跳）
        StartMarkerTimer();   // ★ v5.5 红叉独立快节拍
        StartUltTimer();      // ★ v6.9.1 终极技能也用独立线程（以前和红叉共用 → 拖慢红叉响应）
        StartIconTimer();
        StartNudgePoll();     // ★ v7.7 微调键的第三条通道：直接查按键状态（独占全屏里最可靠，你按 X 就是靠这条路）
        InstallUltKeyHook();   // ★ v6.5 监听释放键（按 X 就知道你放技能了）
        StartCfgWatch();      // 盯着 config.ini：你在外面改了音效，程序自动重载、立即生效，不再覆盖
        
Log("==== 击杀音效助手 v1 界面与壁纸版 启动====");
        Log("换音效：界面里点“浏览…”选完立即生效（或直接改 config.ini，程序会自动重载生效）");
        
Log("音效: " + (string.IsNullOrEmpty(killSound) ? "(未选择)" : killSound) + "  采样=" + SAMPLE_MS + "ms  金色进入阈值=" + GOLD_ENTER);
        
Log("当前模式: " + (gameMode == 1 ? "使命战场（击杀栏2行 + 破甲图标提示）" : "多人模式（击杀栏3行）"));
        Log("  多人时序: 采样=" + mpSampleMs + "ms 进入确认=" + mpEnterConfirm + "帧 冷却=" + mpTriggerCd + "ms");
        Log("  战场时序: 采样=" + brSampleMs + "ms 进入确认=" + brEnterConfirm + "帧 冷却=" + brTriggerCd + "ms");
        Log("  多人那套: 框 X=" + mpFeedX + " 宽=" + mpFeedW + " 行1/" + mpSlotY[0] + " 行2/" + mpSlotY[1] + " 行3/" + mpSlotY[2] + " 行数=" + mpSlotCount + "   击杀音效=" + ShowPath(mpKillSound) + "   连杀共用此音效");
        Log("  战场那套: 框 X=" + brFeedX + " 宽=" + brFeedW + " 行1/" + brSlotY[0] + " 行2/" + brSlotY[1] + " 行3/" + brSlotY[2] + " 行数=" + brSlotCount + "   击杀音效=" + ShowPath(brKillSound) + "   连杀音效=" + ShowPath(brMultiSound));
        Log("  破甲音效=" + ShowPath(iconSound));
        Log("  战场击倒识别：红底小人，首次可信匹配立即提交音效。");
        Log("  开局倒计时音乐=" + ShowPath(icon2Sound) + "  「1」确认后按首次识别计时 " + BattleCountdownClock.DelayMs + "ms");
        Log("判定: 最新击杀在最上面；金色行数增加 或 顶部插入新金色行 → 触发；行保持金色不重复触发");
        Log("★ 死亡判定(仅多人): " + (deathReplayEnabled ? "阵亡回放识别（认左上角「阵亡回放」标题，比击杀栏直接）" : "已关闭")
            + (killbarDeathEnabled ? " + 击杀栏旧判定（两层保险）" : "")   // ★ v7.0
            + "   使命战场模式不参与死亡判定");
        string mname = (killMethod == 0 ? "准星击杀标记（红叉优先，得分与本人击杀栏兜底）" : killMethod == 1 ? "左侧击杀栏文字（旧方式）" : "两者都用（红叉+击杀栏配对，同一次只响一声）");
        Log("★ 多人模式判定方式: " + mname);
        if (killMethod != 1)
        {
            Rectangle mr = MarkRect();
            Log("  击杀标记框: (" + mr.X + "," + mr.Y + ") " + mr.Width + "x" + mr.Height
                + "  四臂每条≥" + MARK_ARM_MIN + " 个粉红像素、中心≤" + MARK_CENTER_MAX + "（实测击杀瞬间四臂 170~193、中心 0）");
        }
        Log("  使命战场判定方式: " + (brKillMethod == 0 ? "准星击杀标记" : brKillMethod == 1 ? "左侧击杀栏（默认）" : "两者都用"));
        Log("  再次武装门槛(行必须先非金这么久才算新行): " + ARM_MS + "ms"
            + (ARM_MS <= 0 ? "（v5.4 起默认 0：只有 2 帧≈30ms 的底限，连杀太快也不会漏）" : ""));
        Log("  满列换行检测(红字): " + (shiftDetectEnabled ? "已开启（受害区 X=" + victimX + "）" : "关闭（默认，用金色分布旧逻辑）"));
        
Log("检测框: 行1Y=" + slotY[0] + " 行2Y=" + slotY[1] + " 行3Y=" + slotY[2] + " 行高=" + ROW_H +
            " 左区X=" + FEED_X + " 宽=" + FEED_W + "（Ctrl+Alt+W 可在屏幕上看到框）");
        
Log("命令行=[" + startupArgs + "] showBoxOnStart=" + showBoxOnStart);
    
}
    /* ==================== 界面 ==================== */
    /* ==================== 界面 v5.0：大页面 · 第一页=多人 / 第二页=使命战场 ==================== */

    void BuildUI()
    {
        Text = "CODM 击杀音效助手 v1 界面与壁纸版";
        Font = new Font("Microsoft YaHei UI", 10f);
        BackColor = Color.FromArgb(245, 247, 250);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        MinimumSize = new Size(1100, 700);
        Icon = MakeIcon();

        /* ---------- 顶栏 ---------- */
        lblTitle = new Label();
        lblTitle.Text = "CODM 击杀音效助手 v1 界面与壁纸版";
        lblTitle.Font = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold);
        lblTitle.ForeColor = Color.FromArgb(30, 60, 120);
        lblTitle.SetBounds(20, 10, 480, 42);
        Controls.Add(lblTitle);

        Label t2 = new Label();
        t2.Text = "只做「截屏识别 + 播放声音」：不注入游戏、不读内存、不改游戏文件、不模拟任何操作";
        t2.ForeColor = Color.Gray;
        t2.SetBounds(500, 22, 700, 24);
        Controls.Add(t2);

        btnToggle = MkBtn2("▶ 开始检测", 0, 0, 180, 38, delegate { ToggleEnabled(null, null); });
        btnFull = MkBtn2("⛶ 全屏 / 窗口", 0, 0, 150, 38, delegate { ToggleFullScreen(); });
        Button btnTray = MkBtn2("→ 缩到托盘", 0, 0, 130, 38, delegate { HideToTray(); });
        Button btnQuit = MkBtn2("退出程序", 0, 0, 110, 38, delegate { Quit(); });
        Controls.Add(btnToggle); Controls.Add(btnFull); Controls.Add(btnTray); Controls.Add(btnQuit);
        btnTrayBtn = btnTray; btnQuitBtn = btnQuit;

        /* ---------- 翻页按钮（① 多人 / ② 终极技能(多人) / ③ 使命战场）---------- */
        btnPage1 = MkBtn2("①  多人模式", 0, 0, 320, 46, delegate { ShowPage(0); });
        btnPage2 = MkBtn2("②  终极技能（多人）", 0, 0, 320, 46, delegate { ShowPage(1); });
        btnPage3 = MkBtn2("③  使命战场", 0, 0, 320, 46, delegate { ShowPage(2); });
        btnPage2.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        btnPage3.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        Controls.Add(btnPage1); Controls.Add(btnPage2); Controls.Add(btnPage3);
        lblPageHint = new Label();
        lblPageHint.Text = "翻到哪一页，就是哪个模式在生效；第 ② 页也是多人模式（终极技能），第 ③ 页才是使命战场";
        lblPageHint.ForeColor = Color.Gray;
        Controls.Add(lblPageHint);

        /* ==================== 第一页：多人模式 ==================== */
        pnlMP = new AppearanceSurface(this);
        pnlMP.AutoScroll = true;
        pnlMP.BackColor = Color.White;
        Controls.Add(pnlMP);
        int y1 = 14, cw = 1520;

        GroupBox m1 = MkGroup(pnlMP, "① 击杀判定方式（多人）", 14, y1, cw, 164); y1 += 174;
        m1.Name = "gDetect";
        radMark = new RadioButton(); radMark.Text = "准星击杀标记（推荐 · 更快更准）"; radMark.SetBounds(24, 30, 300, 26); m1.Controls.Add(radMark);
        radFeed = new RadioButton(); radFeed.Text = "左侧击杀栏文字（旧方式）"; radFeed.SetBounds(350, 30, 260, 26); m1.Controls.Add(radFeed);
        radBoth = new RadioButton(); radBoth.Text = "两者都用（红叉+击杀栏配对，同一次只响一声）"; radBoth.SetBounds(630, 30, 420, 26); m1.Controls.Add(radBoth);
        radMark.CheckedChanged += delegate { if (methodSyncing) return; if (radMark.Checked) SetKillMethod(0); };
        radFeed.CheckedChanged += delegate { if (methodSyncing) return; if (radFeed.Checked) SetKillMethod(1); };
        radBoth.CheckedChanged += delegate { if (methodSyncing) return; if (radBoth.Checked) SetKillMethod(2); };
        Label m1a = new Label();
        m1a.Text = "准星击杀标记：优先按红叉形状播放普通或爆头音效，形状不清时再参考得分和本人击杀栏。「两者都用」还允许单独出现的击杀栏记录延后补响。";
        m1a.ForeColor = Color.FromArgb(60, 90, 60); m1a.SetBounds(24, 60, 1400, 24); m1.Controls.Add(m1a);
        Label m1b = new Label(); m1b.Text = "确认帧折算(ms/帧)："; m1b.SetBounds(24, 96, 150, 24); m1.Controls.Add(m1b);
        numSample = new NumericUpDown();
        numSample.SetBounds(176, 94, 80, 26); numSample.Minimum = 10; numSample.Maximum = 200; numSample.Increment = 5;
        m1.Controls.Add(numSample);
        Label m1c = new Label(); m1c.Text = "（v5.6：约 7ms 一帧）"; m1c.ForeColor = Color.Gray; m1c.SetBounds(268, 96, 170, 24); m1.Controls.Add(m1c);
        chkOverlay = new CheckBox(); chkOverlay.Text = "显示小状态条（鼠标点击穿透，不挡操作）"; chkOverlay.SetBounds(660, 94, 360, 26); m1.Controls.Add(chkOverlay);
        chkSound = new CheckBox(); chkSound.Text = "启用声音"; chkSound.SetBounds(1060, 94, 140, 26); m1.Controls.Add(chkSound);
        Label m1d = new Label();
        m1d.Text = "改动立即生效并自动保存。核对准星框：按 Ctrl+Alt+W 会在屏幕上画出框（标记框=青色，击杀栏框=黄色）。"
                 + "v5.6：抓屏已统一到检测线程（约 7ms 一帧，实测延迟 5~14ms），这个「确认帧折算」只用来把毫秒阈值折算成帧数，不再决定抓屏快慢。";
        m1d.ForeColor = Color.Gray; m1d.SetBounds(24, 130, 1460, 24); m1.Controls.Add(m1d);

        BuildMpKillAudioUi(ref y1, cw);
        BuildMpHeadshotUi(ref y1,cw);
        BuildMpMedalUi(ref y1,cw);

        GroupBox m4 = MkGroup(pnlMP, "③ 多人 · 检测框校准（把黄框对齐击杀栏三行）", 14, y1, cw, 200); y1 += 210;
        chkBox = new CheckBox(); chkBox.Text = "在屏幕上显示检测框（可边玩边对齐）"; chkBox.SetBounds(24, 28, 360, 26); m4.Controls.Add(chkBox);
        chkBox.CheckedChanged += delegate { bool want = chkBox.Checked; bool now = (calBoxesShown); if (want != now) SetBox(want); SyncBoxChecks(); };
        m4.Controls.Add(MkBtn2("⛔ 关闭检测框", 400, 26, 140, 30, delegate { SetBox(false); SyncBoxChecks(); FlushLog(); }));
        m4.Controls.Add(MkBtn2("📷 拍一张带框的画面", 760, 26, 200, 30, delegate { SaveCalibShot("界面按钮"); }));
        m4.Controls.Add(MkBtn2("标记框读数写进日志", 552, 26, 190, 30, delegate { LogMarkerReading("·手动核对"); }));
        Label m4a = new Label();
        m4a.Text = "快捷键：Ctrl+Alt+W 显示/隐藏 ｜ Ctrl+Alt+↑↓ 上下移 ｜ Ctrl+Alt+←→ 左右移 ｜ Ctrl+Alt+Shift+↑↓ 调行高 ｜ Ctrl+Alt+[ ] 调行距（改完自动保存）";
        m4a.ForeColor = Color.Gray; m4a.SetBounds(24, 62, 1000, 24); m4.Controls.Add(m4a);
        Label m4a2 = new Label();
        m4a2.Text = "独占全屏时框画不到游戏画面上 → 游戏里按 Ctrl+Alt+S 拍一张带框的画面看 ｜ Ctrl+Alt+I = 让方向键改成调破甲图标框";
        m4a2.ForeColor = Color.FromArgb(150, 60, 20); m4a2.SetBounds(1030, 62, 490, 24); m4.Controls.Add(m4a2);
        AddNum(m4, "左区X", 24, 96, out numFeedX, 0, 2500);
        AddNum(m4, "左区宽", 250, 96, out numFeedW, 20, 1200);
        AddNum(m4, "行1Y(最新)", 476, 96, out numRowY[0], 0, 1430);
        AddNum(m4, "行2Y", 702, 96, out numRowY[1], 0, 1430);
        AddNum(m4, "行3Y(最旧)", 928, 96, out numRowY[2], 0, 1430);
        AddNum(m4, "行高", 1154, 96, out numRowH, 10, 200);
        // ★ v7.6 桌面校准用的方向按钮（热键不管用时的兜底：鼠标点一定能动；框就在屏幕上，看得见）
        m4.Controls.Add(MkBtn2("↑ 上移", 24, 170, 70, 28, delegate { NudgeCalib(-2, 0, 0, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("↓ 下移", 98, 170, 70, 28, delegate { NudgeCalib(2, 0, 0, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("← 左移", 172, 170, 70, 28, delegate { NudgeCalib(0, -8, 0, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("→ 右移", 246, 170, 70, 28, delegate { NudgeCalib(0, 8, 0, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("高 +", 320, 170, 60, 28, delegate { NudgeCalib(0, 0, 2, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("高 −", 384, 170, 60, 28, delegate { NudgeCalib(0, 0, -2, 0, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("宽 +", 448, 170, 60, 28, delegate { NudgeCalib(0, 0, 0, 2, "界面按钮"); }));
        m4.Controls.Add(MkBtn2("宽 −", 512, 170, 60, 28, delegate { NudgeCalib(0, 0, 0, -2, "界面按钮"); }));
        Label m4n = new Label();
        m4n.Text = "（按不了热键就点这些：先勾上面的【在屏幕上显示检测框】再点，框会实时跟着动）";
        m4n.ForeColor = Color.Gray; m4n.SetBounds(880, 174, 500, 24); m4.Controls.Add(m4n);
        m4.Controls.Add(MkBtn2("🎯 自动对齐（扫全屏找名字行）", 586, 170, 286, 28, delegate { AutoAlignFeedBox("界面按钮"); }));
        Label m4b = new Label();
        m4b.Text = "说明：框变绿 = 该行判定为「我的击杀」。框没对齐时，先用 Ctrl+Alt+W 看框，再用方向键推。";
        m4b.ForeColor = Color.Gray; m4b.SetBounds(24, 132, 1400, 24); m4.Controls.Add(m4b);

        /* ---------- ⑤ 三杀 BGM（v5.6，只多人模式）---------- */
        GroupBox m5 = MkGroup(pnlMP, "⑤ 多人 · 三杀 BGM（一条命 N 秒内拿下 3 杀就播 · 可随时手动暂停）", 14, y1, cw, 206); y1 += 216;
        m5.BackColor = Color.FromArgb(250, 252, 255);          // 淡蓝底，一眼能看出这是"新功能那一块"
        Label m5a = new Label(); m5a.Text = "音乐文件："; m5a.SetBounds(24, 30, 92, 26); m5.Controls.Add(m5a);
        txtBgm = new TextBox(); txtBgm.SetBounds(124, 28, 796, 28); m5.Controls.Add(txtBgm);
        m5.Controls.Add(MkBtn2("浏览…", 928, 27, 90, 30, delegate { BrowseInto(txtBgm, "bgm"); }));
        btnBgmPause = MkBtn2("⏸ 暂停 BGM", 1026, 27, 150, 30, delegate { ToggleBgm(); });
        m5.Controls.Add(btnBgmPause);
        m5.Controls.Add(MkBtn2("试听", 1184, 27, 80, 30, delegate { TestBgm(); }));
        Label m5g = new Label(); m5g.Text = "（留空 = 不播，只提示）"; m5g.ForeColor = Color.Gray; m5g.SetBounds(1272, 30, 240, 24); m5.Controls.Add(m5g);
        txtBgm.TextChanged += delegate { if (calibReady) { bgmPath = txtBgm.Text.Trim(); WriteConfig(); UpdateBgmLabel(); } };

        Label m5b = new Label(); m5b.Text = "音量："; m5b.SetBounds(24, 76, 92, 26); m5.Controls.Add(m5b);
        sldBgm = MkSlider(m5, 124, 72, 380, bgmVol);
        sldBgm.ValueChanged += delegate
        {
            if (!calibReady) return;
            bgmVol = sldBgm.Value; lblVolBgm.Text = bgmVol + "%";
            try { if (bgmPlayer != null) bgmPlayer.Volume = bgmVol / 100.0; } catch { }
            WriteConfig();
        };
        lblVolBgm = new Label(); lblVolBgm.SetBounds(512, 76, 70, 26); lblVolBgm.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); m5.Controls.Add(lblVolBgm);
        /* 设置项排在滑条右边：这样既好看，也不会被滑条那块底盖住（TrackBar 控件是 56px 高） */
        chkBgm = new CheckBox(); chkBgm.Text = "启用"; chkBgm.SetBounds(600, 76, 80, 26); m5.Controls.Add(chkBgm);
        chkBgm.CheckedChanged += delegate {
            if(!calibReady || soundBoxSyncing)return;
            bgmEnabled=chkBgm.Checked;
            if(!bgmEnabled){System.Threading.Interlocked.Increment(ref bgmGeneration);if(bgmPlaying || bgmManualPaused)StopBgm("关闭连杀音乐");bgmManualPaused=false;}
            WriteConfig();UpdateBgmLabel();
        };
        chkBgmLoop = new CheckBox(); chkBgmLoop.Text = "循环播放"; chkBgmLoop.SetBounds(690, 76, 120, 26); m5.Controls.Add(chkBgmLoop);
        chkBgmLoop.CheckedChanged += delegate { if (!calibReady) return; bgmLoop = chkBgmLoop.Checked; WriteConfig(); };
        Label m5d = new Label(); m5d.Text = "判定窗口(秒)："; m5d.SetBounds(830, 76, 118, 26); m5.Controls.Add(m5d);
        numBgmSec = new NumericUpDown(); numBgmSec.SetBounds(952, 74, 76, 26); numBgmSec.Minimum = 2; numBgmSec.Maximum = 120;
        m5.Controls.Add(numBgmSec);
        numBgmSec.ValueChanged += delegate { if (!calibReady) return; bgmWindowSec = (int)numBgmSec.Value; WriteConfig(); UpdateBgmLabel(); };
        Label m5e = new Label(); m5e.Text = "需要击杀数："; m5e.SetBounds(1046, 76, 108, 26); m5.Controls.Add(m5e);
        numBgmNeed = new NumericUpDown(); numBgmNeed.SetBounds(1158, 74, 76, 26); numBgmNeed.Minimum = 2; numBgmNeed.Maximum = 10;
        m5.Controls.Add(numBgmNeed);
        numBgmNeed.ValueChanged += delegate { if (!calibReady) return; bgmNeedKills = (int)numBgmNeed.Value; WriteConfig(); UpdateBgmLabel(); };
        Label m5h = new Label(); m5h.Text = "例：15 秒内 3 杀"; m5h.ForeColor = Color.Gray; m5h.SetBounds(1250, 76, 240, 24); m5.Controls.Add(m5h);

        lblBgm = new Label(); lblBgm.SetBounds(24, 132, 1460, 26);
        lblBgm.ForeColor = Color.FromArgb(30, 100, 40); lblBgm.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold); m5.Controls.Add(lblBgm);
        Label m5f = new Label();
        m5f.Text = "规则：一条命里拿到设定的人头数就开播（被击杀会清零这一条命的人头）。没有手动暂停时，你被打死音乐立刻停；" +
                   "手动暂停后完全听你的（不会自动开播、也不会被自动停）。Ctrl+Alt+B = 暂停/继续。";
        m5f.ForeColor = Color.Gray; m5f.SetBounds(24, 158, 1460, 22); m5.Controls.Add(m5f);
        /* ★ v7.1 暂停行为选项：勾上 = 手动暂停只是停当前这首歌，三杀达成照样自动重新开播。
         *   （放在原"认你死了要靠击杀栏通道"那行警告的位置 —— 死亡判定 v7.0 起改为阵亡回放识别，
         *     和判定方式无关了，那条警告已过时） */
        chkBgmPauseAuto = new CheckBox();
        chkBgmPauseAuto.Text = "⏸ 手动暂停后，三杀照样自动开播";
        chkBgmPauseAuto.SetBounds(24, 180, 380, 26);
        chkBgmPauseAuto.CheckedChanged += delegate
        {
            if (!calibReady) return;
            bgmPauseAutoStart = chkBgmPauseAuto.Checked;
            WriteConfig();
            Log(bgmPauseAutoStart
                ? "✔ 已开启：手动暂停只停当前这首歌，下一次三杀达成仍会自动重新开播"
                : "已关闭：手动暂停期间三杀达成不会自动播放（老行为）");
            FlushLog();
        };
        m5.Controls.Add(chkBgmPauseAuto);
        Label m5i = new Label();
        m5i.Text = "勾上 = 暂停只停当前这首歌，下一次三杀达成仍会自动重新开播；不勾 = 暂停期间三杀达成不会响（老行为）。你死了停 BGM 走「阵亡回放识别」，不受这个开关影响。";
        m5i.ForeColor = Color.Gray; m5i.SetBounds(414, 182, 1080, 24); m5.Controls.Add(m5i);

        /* ---------- ⑥ 预留功能位（v5.6：先占位置，以后再往这里加功能）---------- */
        GroupBox m6 = MkGroup(pnlMP, "⑥ 预留功能位（给以后的新功能留的位置 · 现在是灰的，接到就能用）", 14, y1, cw, 130); y1 += 140;
        Label m6a = new Label();
        m6a.Text = "以后你想加的新功能直接接到这三个位置，配置项 预留1 / 预留2 / 预留3 已经写好并会保存。";
        m6a.ForeColor = Color.Gray; m6a.SetBounds(24, 26, 1400, 24); m6.Controls.Add(m6a);
        for (int pi = 1; pi <= 3; pi++)
        {
            CheckBox chk = new CheckBox();
            chk.Text = "预留位 " + pi;
            chk.SetBounds(24 + (pi - 1) * 420, 56, 110, 26);
            chk.Enabled = false;                     // 还没做，先禁用，不会被误点
            m6.Controls.Add(chk);
            Button pb = MkBtn2("＋ 待添加功能", 140 + (pi - 1) * 420, 52, 170, 30, delegate { });
            pb.Enabled = false;
            m6.Controls.Add(pb);
            Label pn = new Label();
            pn.Text = "（未启用）";
            pn.ForeColor = Color.Silver;
            pn.SetBounds(316 + (pi - 1) * 420, 58, 90, 24);
            m6.Controls.Add(pn);
        }
        Label m6b = new Label();
        m6b.Text = "说明：这三个位置现在是禁用状态，点不了、也不会影响任何现有逻辑。";
        m6b.ForeColor = Color.Gray; m6b.SetBounds(24, 92, 1400, 24); m6.Controls.Add(m6b);

        /* ==================== 第二页：使命战场 ==================== */
        pnlBR = new AppearanceSurface(this);
        pnlBR.AutoScroll = true;
        pnlBR.BackColor = Color.White;
        Controls.Add(pnlBR);
        int y2 = 14;

        GroupBox b1 = MkGroup(pnlBR, "① 击杀判定方式（使命战场）", 14, y2, cw, 144); y2 += 154;
        b1.Name = "gDetectBr";
        radBrMark = new RadioButton(); radBrMark.Text = "红叉优先，个人淘汰栏兜底"; radBrMark.SetBounds(24, 30, 320, 26); b1.Controls.Add(radBrMark);
        radBrFeed = new RadioButton(); radBrFeed.Text = "旧击杀框通道（已停用）"; radBrFeed.Enabled=false; radBrFeed.SetBounds(370, 30, 300, 26); b1.Controls.Add(radBrFeed);
        radBrBoth = new RadioButton(); radBrBoth.Text = "旧双通道（已停用）"; radBrBoth.Enabled=false; radBrBoth.SetBounds(690, 30, 380, 26); b1.Controls.Add(radBrBoth);
        radBrMark.CheckedChanged += delegate { if (methodSyncing) return; if (radBrMark.Checked) SetKillMethodFor(1, 0); };
        radBrFeed.CheckedChanged += delegate { if (methodSyncing) return; if (radBrFeed.Checked) SetKillMethodFor(1, 1); };
        radBrBoth.CheckedChanged += delegate { if (methodSyncing) return; if (radBrBoth.Checked) SetKillMethodFor(1, 2); };
        Label b1a = new Label(); b1a.Text = "采样间隔(ms)："; b1a.SetBounds(24, 66, 110, 24); b1.Controls.Add(b1a);
        numBrSample = new NumericUpDown();
        numBrSample.SetBounds(140, 64, 80, 26); numBrSample.Minimum = 10; numBrSample.Maximum = 200; numBrSample.Increment = 5;
        numBrSample.ValueChanged += delegate { if (calibReady) { brSampleMs = (int)numBrSample.Value; if (gameMode == 1) { SAMPLE_MS = brSampleMs; try { ApplyTickInterval(); } catch { } } WriteConfig(); } };
        b1.Controls.Add(numBrSample);
        Label b1b = new Label(); b1b.Text = "红叉确认后播放普通或爆头音效；个人淘汰栏仅在红叉未确认时补报。";
        b1b.ForeColor = Color.Gray; b1b.SetBounds(240, 66, 1200, 24); b1.Controls.Add(b1b);
        Label b1c = new Label(); b1c.Text = "翻到这一页切换到使命战场。击倒和破甲使用各自的提示音。";
        b1c.ForeColor = Color.FromArgb(60, 90, 60); b1c.SetBounds(24, 100, 1200, 24); b1.Controls.Add(b1c);

        GroupBox b2 = MkGroup(pnlBR, "② 战场 · 击杀音效（可换文件 + 音量）", 14, y2, cw, 130); y2 += 140;
        b2.Name = "gSoundBr";
        Label b2a = new Label(); b2a.Text = "音效文件："; b2a.SetBounds(24, 30, 92, 26); b2.Controls.Add(b2a);
        txtBrKill = new TextBox(); txtBrKill.SetBounds(124, 28, 876, 28); b2.Controls.Add(txtBrKill);
        b2.Controls.Add(MkBtn2("浏览…", 1010, 27, 90, 30, delegate { BrowseInto(txtBrKill, "brkill"); }));
        b2.Controls.Add(MkBtn2("试听", 1108, 27, 80, 30, delegate { PlaySoundFile(txtBrKill.Text.Trim(), "试听·战场击杀音效", brKillVol); }));
        Label b2b = new Label(); b2b.Text = "音量："; b2b.SetBounds(24, 76, 92, 26); b2.Controls.Add(b2b);
        sldBrKill = MkSlider(b2, 124, 72, 456, brKillVol);
        sldBrKill.ValueChanged += delegate { if (calibReady) { brKillVol = sldBrKill.Value; lblVolBrKill.Text = brKillVol + "%"; OnVolumeChanged("brkill"); } };
        lblVolBrKill = new Label(); lblVolBrKill.SetBounds(592, 76, 90, 26); lblVolBrKill.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); b2.Controls.Add(lblVolBrKill);
        BuildBattleHeadshotUi(ref y2,cw);

        GroupBox b3 = MkGroup(pnlBR, "③ 战场 · 击倒音效（红底小人）", 14, y2, cw, 130); y2 += 140;
        Label b3a = new Label(); b3a.Text = "音效文件："; b3a.SetBounds(24, 30, 92, 26); b3.Controls.Add(b3a);
        txtBrMulti = new TextBox(); txtBrMulti.SetBounds(124, 28, 876, 28); b3.Controls.Add(txtBrMulti);
        b3.Controls.Add(MkBtn2("浏览…", 1010, 27, 90, 30, delegate { BrowseInto(txtBrMulti, "brmulti"); }));
        b3.Controls.Add(MkBtn2("试听", 1108, 27, 80, 30, delegate { PlaySoundFile(txtBrMulti.Text.Trim(), "试听·战场击倒音效", knockVol); }));
        b3.Controls.Add(MkBtn2("查看红底小人识别记录", 1196, 27, 330, 30, delegate { KnockSelfTest(); }));
        b3.Controls.Add(MkBtn2("📷 存下击杀栏各行的原图", 1534, 27, 300, 30, delegate { SaveFeedRowsNow("界面"); }));
        Label b3b = new Label(); b3b.Text = "音量："; b3b.SetBounds(24, 76, 92, 26); b3.Controls.Add(b3b);
        sldBrMulti = MkSlider(b3, 124, 72, 456, knockVol);
        sldBrMulti.ValueChanged += delegate { if (calibReady) { knockVol = sldBrMulti.Value; lblVolBrMulti.Text = knockVol + "%"; OnVolumeChanged("brmulti"); } };
        lblVolBrMulti = new Label(); lblVolBrMulti.SetBounds(592, 76, 90, 26); lblVolBrMulti.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); b3.Controls.Add(lblVolBrMulti);

        GroupBox b4 = MkGroup(pnlBR, "④ 破甲图标提示（出现破甲图标就播放音效 · 仅战场生效）", 14, y2, cw, 206); y2 += 216;
        b4.Name = "gIcon";
        chkIcon = new CheckBox(); chkIcon.Text = "启用破甲图标提示"; chkIcon.SetBounds(24, 28, 200, 26); b4.Controls.Add(chkIcon);
        chkIcon.CheckedChanged += delegate { iconEnabled = chkIcon.Checked; WriteConfig(); };
        Label b4a = new Label(); b4a.Text = "音效文件："; b4a.SetBounds(240, 28, 100, 26); b4.Controls.Add(b4a);
        txtIcon = new TextBox(); txtIcon.SetBounds(340, 26, 640, 28); b4.Controls.Add(txtIcon);
        b4.Controls.Add(MkBtn2("浏览…", 990, 25, 90, 30, delegate { BrowseInto(txtIcon, "icon"); }));
        b4.Controls.Add(MkBtn2("试听", 1088, 25, 80, 30, delegate { BattlePreviewArmor(txtIcon.Text.Trim(),iconVol); }));
        // ★ v7.6 用按键直接微调这个破甲图标框（你要的功能）：勾上以后 Ctrl+Alt+方向键 调它，不勾 = 调击杀栏框
        chkIconNudge = new CheckBox();
        chkIconNudge.Text = "方向键微调这个图标框（不勾=调击杀栏框）";
        chkIconNudge.SetBounds(1180, 28, 330, 26);
        chkIconNudge.Checked = nudgeIconBox;
        chkIconNudge.CheckedChanged += delegate
        {
            if (!calibReady) return;
            nudgeIconBox = chkIconNudge.Checked;
            WriteConfig();
            if (nudgeUiSync) return;      // 这次是 Ctrl+Alt+I 改的 → 日志在 ToggleNudgeTarget 里已经写过，不重复
            Log(nudgeIconBox ? "🎯 微调目标 → 破甲图标框（Ctrl+Alt+方向键现在调它）" : "🎯 微调目标 → 击杀栏框");
            FlushLog();
            UpdateNudgeTargetLabel();
            ShowToast(nudgeIconBox ? "🎯 方向键现在调：破甲图标框" : "🎯 方向键现在调：击杀栏框");
        };
        b4.Controls.Add(chkIconNudge);
        // ★ v7.9c 让"方向键现在调哪个框"一眼可见（以前只有勾选框，勾没勾都得自己猜）
        lblNudgeNow = new Label();
        lblNudgeNow.SetBounds(1180, 58, 330, 24);
        lblNudgeNow.ForeColor = Color.FromArgb(20, 110, 60);
        lblNudgeNow.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        b4.Controls.Add(lblNudgeNow);
        Label b4b = new Label(); b4b.Text = "音量："; b4b.SetBounds(24, 74, 92, 26); b4.Controls.Add(b4b);
        sldIcon = MkSlider(b4, 124, 70, 456, iconVol);
        sldIcon.ValueChanged += delegate { if (calibReady) { iconVol = sldIcon.Value; lblVolIcon.Text = iconVol + "%"; OnVolumeChanged("icon"); } };
        lblVolIcon = new Label(); lblVolIcon.SetBounds(592, 74, 90, 26); lblVolIcon.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); b4.Controls.Add(lblVolIcon);
        lblIcon = new Label(); lblIcon.ForeColor = Color.FromArgb(150, 90, 20); lblIcon.SetBounds(700, 74, 800, 26); b4.Controls.Add(lblIcon);
        AddNum(b4, "图标X", 24, 134, out numIconX, 0, 2500);
        AddNum(b4, "图标Y", 250, 134, out numIconY, 0, 1430);
        AddNum(b4, "图标宽", 476, 134, out numIconW, 60, 1200);
        AddNum(b4, "图标高", 702, 134, out numIconH, 60, 1200);
        Label b4c = new Label();
        b4c.Text = "这几项是识别参数（阈值/扫描间隔），一般不用动。★ 想让 Ctrl+Alt+方向键（或小键盘 8/2/4/6）直接推这个橙色图标框：勾右边那个框，或按一次 Ctrl+Alt+I；每次微调都会在日志里写一行 🎯（这样「按键到没到程序」一看就知道）。按 Ctrl+Alt+S 能拍一张带框的画面，上面直接画着图标实际位置。";
        b4c.ForeColor = Color.Gray; b4c.SetBounds(24, 172, 1400, 24); b4.Controls.Add(b4c);

        GroupBox b5 = MkGroup(pnlBR, "⑤ 开局倒计时 BGM", 14, y2, cw, 214); y2 += 224;
        b5.Name = "gIcon2";
        chkIcon2 = new CheckBox(); chkIcon2.Text = "启用开局倒计时 BGM"; chkIcon2.SetBounds(24, 28, 200, 26); b5.Controls.Add(chkIcon2);
        chkIcon2.CheckedChanged += delegate {
            if(!calibReady || soundBoxSyncing)return;
            icon2Enabled=chkIcon2.Checked;if(!icon2Enabled)StopIcon2Audio();WriteConfig();
        };
        Label b5a = new Label(); b5a.Text = "音乐文件："; b5a.SetBounds(240, 28, 100, 26); b5.Controls.Add(b5a);
        txtIcon2 = new TextBox(); txtIcon2.SetBounds(340, 26, 640, 28); b5.Controls.Add(txtIcon2);
        b5.Controls.Add(MkBtn2("浏览…", 990, 25, 90, 30, delegate { BrowseInto(txtIcon2, "icon2"); }));
        b5.Controls.Add(MkBtn2("试听音乐", 1088, 25, 110, 30, delegate { PlayIcon2Music(); }));
        Label b5b = new Label(); b5b.Text = "音量："; b5b.SetBounds(24, 74, 92, 26); b5.Controls.Add(b5b);
        sldIcon2 = MkSlider(b5, 124, 70, 456, icon2Vol);
        sldIcon2.ValueChanged += delegate
        {
            if (calibReady)
            {
                icon2Vol = sldIcon2.Value; lblVolIcon2.Text = icon2Vol + "%"; OnVolumeChanged("icon2");
                try { if (wpfMusic != null) wpfMusic.Volume = icon2Vol / 100.0; } catch { }
            }
        };
        lblVolIcon2 = new Label(); lblVolIcon2.SetBounds(592, 74, 90, 26); lblVolIcon2.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); b5.Controls.Add(lblVolIcon2);
        b5.Controls.Add(MkBtn2("⏸ 暂停 / 继续音乐", 700, 70, 190, 30, delegate { ToggleIcon2Music(); }));
        Label b5c = new Label(); b5c.Text = "识别到部署倒数「1」后，1.5 秒播放";
        b5c.ForeColor = Color.Gray; b5c.SetBounds(24, 134, 440, 24); b5.Controls.Add(b5c);
        lblIcon2 = new Label(); lblIcon2.ForeColor = Color.FromArgb(120, 60, 150);
        lblIcon2.SetBounds(475, 134, 675, 24); b5.Controls.Add(lblIcon2);

        GroupBox b6 = MkGroup(pnlBR, "⑥ 战场 · 检测框校准", 14, y2, cw, 200); y2 += 210;
        Label b6a = new Label();
        b6a.Text = "快捷键同上：Ctrl+Alt+W 显示框（战场这套框在切到使命战场时生效）｜方向键推动 ｜ 改完自动保存";
        b6a.ForeColor = Color.Gray; b6a.SetBounds(24, 30, 1400, 24); b6.Controls.Add(b6a);
        // ★ v7.4 战场页补回"显示检测框"这个开关（多人页在④里，这边以前只有一行灰字提示，
        //   在战场页调框时找不到开关）。它和多人页那个是同一个开关，两边勾选状态自动同步。
        chkBoxBR = new CheckBox(); chkBoxBR.Text = "在屏幕上显示检测框（可边玩边对齐）"; chkBoxBR.SetBounds(24, 142, 360, 26); b6.Controls.Add(chkBoxBR);
        chkBoxBR.CheckedChanged += delegate { bool want = chkBoxBR.Checked; bool now = (calBoxesShown); if (want != now) SetBox(want); SyncBoxChecks(); };
        b6.Controls.Add(MkBtn2("⛔ 关闭检测框", 400, 140, 140, 30, delegate { SetBox(false); SyncBoxChecks(); FlushLog(); }));
        b6.Controls.Add(MkBtn2("📷 拍一张带框的画面", 548, 140, 200, 30, delegate { SaveCalibShot("界面按钮"); }));
        Label b6c = new Label();
        b6c.Text = "（多人页④里的那个开关和这个是同一个，勾选状态两边自动保持一致）";
        b6c.ForeColor = Color.Gray; b6c.SetBounds(760, 144, 700, 24); b6.Controls.Add(b6c);
        AddNum(b6, "左区X", 24, 66, out numBrFeedX, 0, 2500);
        AddNum(b6, "左区宽", 250, 66, out numBrFeedW, 20, 1200);
        AddNum(b6, "行1Y(最新)", 476, 66, out numBrRowY[0], 0, 1430);
        AddNum(b6, "行2Y(最旧)", 702, 66, out numBrRowY[1], 0, 1430);
        AddNum(b6, "行高", 928, 66, out numBrRowH, 10, 120);
        // ★ v7.6 桌面校准用的方向按钮（同多人页；战场这套框在切到使命战场时生效）
        b6.Controls.Add(MkBtn2("↑ 上移", 24, 172, 70, 26, delegate { NudgeCalib(-2, 0, 0, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("↓ 下移", 98, 172, 70, 26, delegate { NudgeCalib(2, 0, 0, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("← 左移", 172, 172, 70, 26, delegate { NudgeCalib(0, -8, 0, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("→ 右移", 246, 172, 70, 26, delegate { NudgeCalib(0, 8, 0, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("高 +", 320, 172, 60, 26, delegate { NudgeCalib(0, 0, 2, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("高 −", 384, 172, 60, 26, delegate { NudgeCalib(0, 0, -2, 0, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("宽 +", 448, 172, 60, 26, delegate { NudgeCalib(0, 0, 0, 2, "界面按钮"); }));
        b6.Controls.Add(MkBtn2("宽 −", 512, 172, 60, 26, delegate { NudgeCalib(0, 0, 0, -2, "界面按钮"); }));
        Label b6n = new Label();
        b6n.Text = "（微调目标由战场页④那个勾选框决定：勾上=调破甲图标框）";
        b6n.ForeColor = Color.Gray; b6n.SetBounds(880, 176, 500, 24); b6.Controls.Add(b6n);
        b6.Controls.Add(MkBtn2("🎯 自动对齐（扫全屏找名字行）", 586, 172, 286, 26, delegate { AutoAlignFeedBox("界面按钮"); }));
        Label b6b = new Label();
        b6b.Text = "击倒使用上方红底小人。位置有偏差时，在可视化校准中调整「击倒提示」。";
        b6b.ForeColor = Color.Gray; b6b.SetBounds(24, 104, 1400, 24); b6.Controls.Add(b6b);

        /* ==================== 第②页：终极技能（多人专属，v6.0）==================== */
        pnlUlt = new AppearanceSurface(this);
        pnlUlt.AutoScroll = true;
        pnlUlt.BackColor = Color.White;
        Controls.Add(pnlUlt);
        int y3 = 14;

        GroupBox u1 = MkGroup(pnlUlt, "① 终极技能 · 怎么判定（先读这段，标定只要做一次）", 14, y3, cw, 120); y3 += 130;
        Label u1a = new Label();
        u1a.Text = "原理：程序把「充能满格」和「技能用完」这两张画面记下来，之后每 100ms 看一眼当前画面在两者之间的位置，算出【充能百分比】。";
        u1a.ForeColor = Color.FromArgb(40, 70, 130); u1a.SetBounds(24, 28, 1460, 24); u1.Controls.Add(u1a);
        Label u1b = new Label();
        u1b.Text = "① 充能满格（还没放）→ 记作 100%    ② 技能放出去、条开始从顶部往逆时针减少 → 一旦发现百分比往下掉，立刻播【台词 + 背景音乐】";
        u1b.ForeColor = Color.Gray; u1b.SetBounds(24, 54, 1460, 24); u1.Controls.Add(u1b);
        Label u1c = new Label();
        u1c.Text = "③ 能量条消耗完 → 背景音乐停止（台词本来就只有一句，早就播完了）。每个终极技能各标定一次、各配两条音频，互不干扰。";
        u1c.ForeColor = Color.Gray; u1c.SetBounds(24, 80, 1460, 24); u1.Controls.Add(u1c);

        GroupBox u2 = MkGroup(pnlUlt, "② 选哪个终极技能 + 两条音频（台词 / 背景音乐）", 14, y3, cw, 262); y3 += 272;
        Label u2a = new Label(); u2a.Text = "技能编号："; u2a.SetBounds(24, 32, 100, 26); u2.Controls.Add(u2a);
        cmbUlt = new ComboBox();
        cmbUlt.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbUlt.SetBounds(124, 30, 110, 26);
        for (int ci = 1; ci <= ULT_MAX; ci++) cmbUlt.Items.Add("技能 " + ci);
        u2.Controls.Add(cmbUlt);
        cmbUlt.SelectedIndexChanged += delegate
        {
            if (!calibReady) return;
            int pick = cmbUlt.SelectedIndex + 1;
            if (pick == ultSkillIndex) return;
            ultSkillIndex = pick;
            ultArmed = false; ultRunning = false; StopUltAudio("切换终极技能");
            WriteConfig();
            UltApplyToUI();
            ReloadUltRefs();
            Log("已切换到终极技能 #" + ultSkillIndex + (ultName[ultSkillIndex].Length > 0 ? "（" + ultName[ultSkillIndex] + "）" : ""));
            FlushLog();
        };
        Label u2b = new Label(); u2b.Text = "名称/备注："; u2b.SetBounds(252, 32, 100, 26); u2.Controls.Add(u2b);
        txtUltName = new TextBox(); txtUltName.SetBounds(356, 30, 360, 28); u2.Controls.Add(txtUltName);
        txtUltName.TextChanged += delegate { if (calibReady && ultSkillIndex >= 1) { ultName[ultSkillIndex] = txtUltName.Text.Trim(); WriteConfig(); } };
        chkUltUse = new CheckBox(); chkUltUse.Text = "启用这个技能（不启用 = 不放它的音频）"; chkUltUse.SetBounds(740, 32, 340, 26); u2.Controls.Add(chkUltUse);
        chkUltUse.CheckedChanged += delegate { if (calibReady) { ultUse[ultSkillIndex] = chkUltUse.Checked ? 1 : 0; if(!chkUltUse.Checked)EndUltRun("禁用技能",true); WriteConfig(); UpdateUltLabel(); } };

        Label u2c = new Label(); u2c.Text = "台词音频："; u2c.SetBounds(24, 60, 100, 26); u2.Controls.Add(u2c);
        Label u2c2 = new Label(); u2c2.Text = "（可配多条，每放一次技能播其中一条）"; u2c2.SetBounds(124, 60, 300, 26); u2c2.ForeColor = Color.Gray; u2.Controls.Add(u2c2);
        // ★ v7.1 台词改成【列表】：可以放多条，选一条固定播 / 每次随机 / 按顺序轮换
        lstUltVoice = new ListBox();
        lstUltVoice.SetBounds(24, 88, 640, 88);
        lstUltVoice.IntegralHeight = false;
        lstUltVoice.SelectionMode = SelectionMode.One;
        lstUltVoice.DoubleClick += delegate { TestUltVoiceSelected(); };
        u2.Controls.Add(lstUltVoice);
        u2.Controls.Add(MkBtn2("➕ 添加多条台词…", 676, 62, 150, 30, delegate { AddUltVoiceFiles(); }));
        u2.Controls.Add(MkBtn2("🗑 删除选中", 676, 96, 150, 30, delegate { RemoveSelectedVoice(); }));
        u2.Controls.Add(MkBtn2("清空列表", 676, 130, 150, 30, delegate { ClearUltVoiceList(); }));
        u2.Controls.Add(MkBtn2("▶ 试听这一条", 836, 62, 150, 30, delegate { TestUltVoiceSelected(); }));
        u2.Controls.Add(MkBtn2("📌 选为固定播放", 836, 96, 150, 30, delegate { SetFixedVoiceFromSelection(); }));
        Label u2cm = new Label(); u2cm.Text = "播放模式："; u2cm.SetBounds(836, 132, 84, 26); u2.Controls.Add(u2cm);
        cmbUltVoiceMode = new ComboBox(); cmbUltVoiceMode.DropDownStyle = ComboBoxStyle.DropDownList;
        cmbUltVoiceMode.Items.Add("固定播选中的那条");
        cmbUltVoiceMode.Items.Add("每次随机");
        cmbUltVoiceMode.Items.Add("按顺序轮换");
        cmbUltVoiceMode.SetBounds(920, 128, 170, 28);
        cmbUltVoiceMode.SelectedIndexChanged += delegate
        {
            if (!calibReady || ultDataSyncing || cmbUltVoiceMode.SelectedIndex < 0) return;
            ultVoiceMode[ultSkillIndex] = cmbUltVoiceMode.SelectedIndex;
            WriteConfig(); RefreshVoiceList(); UpdateUltLabel();
            Log("♪ 终极技能 #" + ultSkillIndex + " 台词播放模式 → " + VoiceModeName(ultSkillIndex));
            FlushLog();
        };
        u2.Controls.Add(cmbUltVoiceMode);
        lblUltVoiceInfo = new Label();
        lblUltVoiceInfo.SetBounds(1096, 128, 340, 30);
        lblUltVoiceInfo.ForeColor = Color.FromArgb(150, 90, 30);
        u2.Controls.Add(lblUltVoiceInfo);
        Label u2d = new Label(); u2d.Text = "音量："; u2d.SetBounds(1096, 58, 56, 26); u2.Controls.Add(u2d);
        sldUltVoice = MkSlider(u2, 1156, 54, 190, 60);
        sldUltVoice.ValueChanged += delegate
        {
            if (!calibReady) return;
            ultVoiceVol[ultSkillIndex] = sldUltVoice.Value;
            if (lblVolUltVoice != null) lblVolUltVoice.Text = sldUltVoice.Value + "%";
            try { if (ultVoicePlayer != null) ultVoicePlayer.Volume = ultVoiceVol[ultSkillIndex] / 100.0; } catch { }   // ★ 正在播也立刻变
            WriteConfig();
            if (!ultDataSyncing) LogUltVolume("台词", sldUltVoice.Value);       // ★ v6.8.4 写日志（界面同步时不算）
        };
        lblVolUltVoice = new Label(); lblVolUltVoice.SetBounds(1414, 76, 70, 26); lblVolUltVoice.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); u2.Controls.Add(lblVolUltVoice);

        Label u2e = new Label(); u2e.Text = "背景音乐："; u2e.SetBounds(24, 186, 100, 26); u2.Controls.Add(u2e);
        Label u2e2 = new Label(); u2e2.Text = "（放技能时开始，循环到技能结束）"; u2e2.SetBounds(124, 186, 240, 26); u2e2.ForeColor = Color.Gray; u2.Controls.Add(u2e2);
        txtUltMusic = new TextBox(); txtUltMusic.SetBounds(372, 184, 590, 28); u2.Controls.Add(txtUltMusic);
        txtUltMusic.TextChanged += delegate { if (calibReady && ultSkillIndex >= 1) { ultMusic[ultSkillIndex] = txtUltMusic.Text.Trim(); WriteConfig(); UpdateUltLabel(); } };
        u2.Controls.Add(MkBtn2("浏览…", 970, 183, 86, 30, delegate { BrowseInto(txtUltMusic, "ultmusic"); }));
        u2.Controls.Add(MkBtn2("试听", 1064, 183, 76, 30, delegate { TestUltAudio(1); }));
        Label u2f = new Label(); u2f.Text = "音量："; u2f.SetBounds(1156, 186, 56, 26); u2.Controls.Add(u2f);
        sldUltMusic = MkSlider(u2, 1216, 182, 190, 60);
        sldUltMusic.ValueChanged += delegate
        {
            if (!calibReady) return;
            ultMusicVol[ultSkillIndex] = sldUltMusic.Value;
            if (lblVolUltMusic != null) lblVolUltMusic.Text = sldUltMusic.Value + "%";
            if (ultMusicPlayer != null) { try { ultMusicPlayer.Volume = ultMusicVol[ultSkillIndex] / 100.0; } catch { } }
            WriteConfig();
            if (!ultDataSyncing) LogUltVolume("背景音乐", sldUltMusic.Value);   // ★ v6.8.4 写日志（界面同步时不算）
        };
        lblVolUltMusic = new Label(); lblVolUltMusic.SetBounds(1414, 186, 70, 26); lblVolUltMusic.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold); u2.Controls.Add(lblVolUltMusic);

        chkUltLoop = new CheckBox(); chkUltLoop.Text = "背景音乐循环播到技能结束"; chkUltLoop.SetBounds(24, 222, 300, 26); u2.Controls.Add(chkUltLoop);
        chkUltLoop.CheckedChanged += delegate { if (calibReady) { ultLoop[ultSkillIndex] = chkUltLoop.Checked ? 1 : 0; WriteConfig(); } };
        Label u2g = new Label();
        u2g.Text = "两条音频各用一个独立播放器：台词放完就结束、音乐循环，它们不会互相打断，也不会影响击杀音效。";
        u2g.ForeColor = Color.Gray; u2g.SetBounds(340, 224, 1140, 26); u2.Controls.Add(u2g);

        GroupBox u3 = MkGroup(pnlUlt, "③ 标定 + 检测框 + 判定参数（默认值就能用）", 14, y3, cw, 260); y3 += 270;
        Label u3a = new Label(); u3a.Text = "标定：满格时点 ①，用完时点 ②"; u3a.SetBounds(24, 28, 360, 26); u3.Controls.Add(u3a);
        u3.Controls.Add(MkBtn2("① 标定满格", 400, 24, 150, 30, delegate { UltCalibrate(true, true); }));
        u3.Controls.Add(MkBtn2("② 标定空", 560, 24, 130, 30, delegate { UltCalibrate(false, true); }));
        u3.Controls.Add(MkBtn2("删除本技能的标定", 700, 24, 170, 30, delegate
        {
            try
            {
                DeleteUltReferenceFiles(ultSkillIndex);
                ReloadUltRefs();
                Log("已删除终极技能 #" + ultSkillIndex + " 的标定文件");
                FlushLog();
            }
            catch (Exception ex) { Log("⚠ 删除失败: " + ex.Message); }
        }));
        chkUltBox = new CheckBox(); chkUltBox.Text = "在屏幕上显示这个框（调框用）"; chkUltBox.SetBounds(890, 28, 240, 26); u3.Controls.Add(chkUltBox);
        chkUltBox.CheckedChanged += delegate { if (chkUltBox.Checked) ShowUltBox(); else HideUltBox(); };
        Label u3p = new Label();
        u3p.Text = "↓ 这是检测框此刻看到的画面（放大显示）：";
        u3p.ForeColor = Color.FromArgb(40, 70, 130); u3p.SetBounds(1140, 24, 360, 24); u3.Controls.Add(u3p);
        picUlt = new PictureBox();
        picUlt.SetBounds(1180, 50, 240, 150);
        picUlt.BorderStyle = BorderStyle.FixedSingle;
        picUlt.SizeMode = PictureBoxSizeMode.Zoom;
        picUlt.BackColor = Color.FromArgb(240, 240, 245);
        u3.Controls.Add(picUlt);
        Label u3q = new Label();
        u3q.Text = "框里应该只有【终极技能图标 + 那圈充能条】。如果这里显示的是别的东西（或一片白/一片黑），说明框位置不对 → 改下面的 框X/框Y/框宽/框高。";
        u3q.ForeColor = Color.FromArgb(150, 90, 30); u3q.SetBounds(1140, 204, 380, 44); u3.Controls.Add(u3q);
        AddNum(u3, "框X", 24, 62, out numUltX, 0, 2500);
        AddNum(u3, "框Y", 250, 62, out numUltY, 0, 1430);
        AddNum(u3, "框宽", 476, 62, out numUltW, 20, 600);
        AddNum(u3, "框高", 702, 62, out numUltH, 20, 600);
        AddNum(u3, "采样节拍(ms)", 928, 62, out numUltSample, 30, 2000);
        AddNum(u3, "确认帧数", 24, 106, out numUltConfirm, 1, 10);
        AddNum(u3, "满格阈值%", 250, 106, out numUltFull, 30, 100);
        AddNum(u3, "结束阈值%", 476, 106, out numUltEnd, 0, 80);
        AddNum(u3, "开始判定幅度%", 702, 106, out numUltDrop, 2, 60);
        AddNum(u3, "最长持续(秒)", 928, 106, out numUltMaxRun, 1, 120);
        Label u3b = new Label();
        u3b.Text = "调框提示：先把框套在终极技能图标（那圈会走的条）外面，稍微留一点边；框太小会把条裁掉，太大容易把旁边的东西也学进去。";
        u3b.ForeColor = Color.Gray; u3b.SetBounds(24, 152, 1100, 24); u3.Controls.Add(u3b);
        lblUlt = new Label(); lblUlt.SetBounds(24, 180, 1150, 26);
        lblUlt.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold); lblUlt.ForeColor = Color.FromArgb(30, 100, 40); u3.Controls.Add(lblUlt);

        GroupBox u4 = MkGroup(pnlUlt, "④ 手动测试 / 状态", 14, y3, cw, 190); y3 += 200;
        u4.Controls.Add(MkBtn2("手动播一次台词", 24, 24, 170, 30, delegate { TestUltAudio(0); }));
        u4.Controls.Add(MkBtn2("手动播一次背景音乐", 202, 24, 190, 30, delegate { TestUltAudio(1); }));
        u4.Controls.Add(MkBtn2("⏹ 全部停止 + 暂停自动播放", 400, 24, 260, 30, delegate
        {
            StopUltAudioNow("你点了【全部停止】");
            SetUltSuspended(true);
        }));
        btnUltResume = MkBtn2("▶ 恢复自动播放", 668, 24, 180, 30, delegate { SetUltSuspended(false); });
        u4.Controls.Add(btnUltResume);
        u4.Controls.Add(MkBtn2("重新载入本技能标定", 856, 24, 190, 30, delegate { ReloadUltRefs(); UpdateUltLabel(); FlushLog(); }));
        u4.Controls.Add(MkBtn2("📷 存一张检测框截图（给我看框到了啥）", 1054, 24, 300, 30, delegate { SaveUltShot("手动"); }));
        Label u4a = new Label();
        u4a.Text = "说明：【全部停止】会连自动播放一起暂停，避免停了又马上被触发；要恢复就点【▶ 恢复自动播放】（或按 Ctrl+Alt+F3）。";
        u4a.ForeColor = Color.Gray; u4a.SetBounds(24, 64, 1460, 24); u4.Controls.Add(u4a);
        lblUltList = new Label(); lblUltList.SetBounds(24, 92, 1460, 44);
        lblUltList.ForeColor = Color.Gray; u4.Controls.Add(lblUltList);
        // ★ v6.8.3 权限相关：游戏里按 X 没反应时，先点这个；右边那个开关用耳朵验证按键有没有被听到
        u4.Controls.Add(MkBtn2("🛡 以管理员身份重启（游戏里按X没反应就点我）", 24, 142, 440, 30, delegate { RestartAsAdmin(); }));
        chkUltBeep = new CheckBox();
        chkUltBeep.Text = "调试：收到按键就响一声（局内听得到=按键被听到了）";
        chkUltBeep.SetBounds(480, 146, 480, 26);
        chkUltBeep.Checked = ultDebugBeep;
        chkUltBeep.CheckedChanged += delegate
        {
            if (!calibReady) return;
            ultDebugBeep = chkUltBeep.Checked;
            WriteConfig();
            Log(ultDebugBeep ? "（已开启按键调试提示音：每收到一次按键就响一声，用来确认游戏里按键有没有被听到）"
                             : "（已关闭按键调试提示音）");
            FlushLog();
        };
        u4.Controls.Add(chkUltBeep);
        // ★ v6.8.3 连拍取证：在界面点一下就开始录检测框画面（每秒 5 张 + 数据），
        //   然后切进游戏按一次 X，回头把 输出\连拍_xxx 文件夹发我 —— 这样即使游戏把快捷键也吞了，
        //   我也能拿到"按 X 前后"的真实画面，照着把判定调准。
        u4.Controls.Add(MkBtn2("📸 连拍记录检测框画面（每秒5张·共40秒）", 980, 142, 460, 30, delegate { StartUltBurst(); }));

        /* ==================== 底部状态栏 ==================== */
        grpBottom = new AppearanceCard(this);
        grpBottom.Text = "运行状态";
        Controls.Add(grpBottom);
        lblRun = new Label();
        lblRun.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);
        lblRun.ForeColor = Color.FromArgb(20, 110, 60);
        grpBottom.Controls.Add(lblRun);
        lblSlots = new Label();
        lblSlots.Font = new Font("Consolas", 10f, FontStyle.Bold);
        grpBottom.Controls.Add(lblSlots);
        lblStat = new Label();
        lblStat.Font = new Font("Consolas", 9f);
        lblStat.ForeColor = Color.FromArgb(60, 60, 60);
        grpBottom.Controls.Add(lblStat);
        lblLast = new Label();
        lblLast.ForeColor = Color.Gray;
        grpBottom.Controls.Add(lblLast);
        grpBottom.Controls.Add(MkBtn2("逐个试听全部音效", 0, 0, 200, 32, delegate { StartSoundTest(); }));
        grpBottom.Controls.Add(MkBtn2("打开输出文件夹（日志）", 0, 0, 220, 32, delegate { try { System.Diagnostics.Process.Start(outDir); } catch { } }));
        grpBottom.Controls.Add(MkBtn2("显示检测框", 0, 0, 140, 32, delegate { SetBox(true); SyncBoxChecks(); }));
        grpBottom.Controls.Add(MkBtn2("关闭检测框", 0, 0, 140, 32, delegate { SetBox(false); SyncBoxChecks(); }));
        Label bot = new Label();
        bot.ForeColor = Color.Gray;
        bot.Text = "关闭窗口 = 缩到托盘继续后台工作（检测、快捷键、音效都照常）｜双击托盘图标重新打开｜Ctrl+Alt+Q 开始/停止检测｜F8 / Esc 关检测框｜PageDown / PageUp 翻页";
        grpBottom.Controls.Add(bot);
        lblBtm = bot;

        /* ==================== 收尾 ==================== */
        uiBuilding = false;
        calibReady = true;
        appInst = this;      // ★ v6.8.4 静态钩子回调需要拿到实例
        HookSoundBox(txtKill, "mpkill");
        HookSoundBox(txtBrKill, "brkill");
        HookSoundBox(txtBrMulti, "brmulti");
        if (txtIcon != null) HookSoundBox(txtIcon, "icon");
        if (txtIcon2 != null) HookSoundBox(txtIcon2, "icon2");
        // ★ 顺序很重要：必须先"同步一次界面"（此时数字框还是最小值，绝不能让事件回写），
        //   再挂 ValueChanged 事件，最后再同步一次。反过来的话，ApplyConfigToUI 里给数字框赋值
        //   会触发 ApplyCalibFromUI，把最小值写进存档 → 检测框被清零（v5.0 踩过一次）。
        ApplyConfigToUI();
        foreach (NumericUpDown cn in calibNums) cn.ValueChanged += delegate { ApplyCalibFromUI(); };
        ApplyConfigToUI();
        ShowPage(gameMode == 1 ? 2 : 0, false);
        LayoutPages();
        Resize += delegate { LayoutPages(); };
        KeyPreview = true;
        KeyDown += delegate (object s, KeyEventArgs ke)
        {
            if (ke.KeyCode == Keys.F8) { ToggleBox(); ke.Handled = true; }
            else if (ke.KeyCode == Keys.Escape && fullScreenMode) { ToggleFullScreen(); ke.Handled = true; }
            else if (ke.KeyCode == Keys.PageDown) { ShowPage(curPage + 1); ke.Handled = true; }
            else if (ke.KeyCode == Keys.PageUp) { ShowPage(curPage - 1); ke.Handled = true; }
        };
        // Mouse wheel scrolls the settings page; mode changes remain explicit.
        FormClosing += delegate (object s, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideToTray(); }
        };
        InitializeCalibrationUi();
        InitializeAppearance();
    InitializeCommonControlHandlers();
    }









    Label lblPageHint;
    Label lblTitle;
Button btnPage1, btnPage2, btnPage3, btnFull, btnTrayBtn, btnQuitBtn;
    Panel pnlMP, pnlBR, pnlUlt;      // pnlUlt = 第三页：终极技能（多人专属）
    int curPage = 0;                  // 0=多人 1=终极技能 2=使命战场
    GroupBox grpBottom;
    TrackBar sldKill, sldBrKill, sldBrMulti, sldIcon, sldIcon2, sldBgm;
    Label lblVolKill, lblVolBrKill, lblVolBrMulti, lblVolIcon, lblVolIcon2;
    TextBox txtBrKill, txtBrMulti;
    NumericUpDown numBrSample, numBrFeedX, numBrFeedW, numBrRowH;
    NumericUpDown[] numBrRowY = new NumericUpDown[3];
    RadioButton radBrMark, radBrFeed, radBrBoth;
    bool fullScreenMode = false;
    Rectangle windowedBounds;
    Timer volDeb;

    GroupBox MkGroup(Control parent, string title, int x, int y, int w, int h)
    {
        GroupBox g = new AppearanceCard(this);
        g.Text = title;
        g.SetBounds(x, y, w, h);
        g.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
        g.ForeColor = Color.FromArgb(40, 60, 110);
        parent.Controls.Add(g);
        return g;
    }


    Button MkBtn2(string text, int x, int y, int w, int h, EventHandler onClick)
    {
        Button b = new Button();
        b.Text = text;
        b.SetBounds(x, y, w, h);
        b.FlatStyle = FlatStyle.System;
        b.Font = new Font("Microsoft YaHei UI", 10f);
        b.Click += onClick;
        return b;
    }

    TrackBar MkSlider(Control parent, int x, int y, int w, int val)
    {
        TrackBar t = new TrackBar();
        t.Minimum = 0; t.Maximum = 100; t.TickFrequency = 10; t.SmallChange = 1; t.LargeChange = 5;
        t.SetBounds(x, y, w, 45);
        t.Value = Math.Max(0, Math.Min(100, val));
        parent.Controls.Add(t);
        return t;
    }

    /* 页面布局：随窗口大小重算（顶栏、翻页条、两个页面、底部状态栏） */

    void LayoutPages()
    {
        if(appearanceReady){LayoutModernAppearance();return;}
        try
        {
            if (pnlMP == null) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            int by = 58;
            if (btnQuitBtn != null) btnQuitBtn.SetBounds(w - 132, by, 116, 38);
            if (btnTrayBtn != null) btnTrayBtn.SetBounds(w - 272, by, 130, 38);
            if (btnFull != null) btnFull.SetBounds(w - 440, by, 158, 38);
            if (btnToggle != null) btnToggle.SetBounds(w - 630, by, 180, 38);
if (btnPage1 != null) btnPage1.SetBounds(14, 104, 320, 46);
if (btnPage2 != null) btnPage2.SetBounds(342, 104, 320, 46);
if (btnPage3 != null) btnPage3.SetBounds(670, 104, 320, 46);
            if (lblPageHint != null) lblPageHint.SetBounds(1010, 116, Math.Max(300, w - 1030), 26);
            {
                int gw = grpBottom.ClientSize.Width;
                int gh = grpBottom.ClientSize.Height;
                // ★ v5.6 修的是这个：以前 4 行状态文字排到 y=92，而按钮行从 y=98 开始 ——
                //   状态文字是整幅宽的不透明 Label，会把下面 4 个按钮的上半边压住
                //   （看上去就是"一片空白挡住了按钮"）。现在 4 行文字紧凑排在 18~94，按钮行单独留在下面。
                if (lblRun != null) lblRun.SetBounds(14, 18, gw - 30, 22);
                if (lblSlots != null) lblSlots.SetBounds(14, 40, gw - 30, 18);
                if (lblStat != null) lblStat.SetBounds(14, 58, gw - 30, 18);
                if (lblLast != null) lblLast.SetBounds(14, 76, gw - 30, 18);
                int byBtn = Math.Max(102, gh - 38);
                int bx = 14;
                foreach (Control c in grpBottom.Controls)
                {
                    if (c is Button && c != null)
                    {
                        Button bb = (Button)c;
                        bb.SetBounds(bx, byBtn, bb.Width, 32);
                        bx += bb.Width + 8;
                    }
                }
                if (lblBtm != null)
                    lblBtm.SetBounds(Math.Min(bx + 10, Math.Max(10, gw - 460)), byBtn + 5, 440, 22);
            }
            int top = 158, bottom = 150;
            int ph = h - top - bottom - 2;
            if (ph < 200) ph = 200;
            pnlMP.SetBounds(8, top, w - 16, ph);
            pnlBR.SetBounds(8, top, w - 16, ph);
            if (pnlUlt != null) pnlUlt.SetBounds(8, top, w - 16, ph);
        }
        catch { }
    }


    /* 翻页：第一页=多人，第二页=使命战场；翻页同时切换模式（两页各管自己那一套） */
    void ShowPage(int page)
    {
        ShowPage(page, true);
    }

    void ShowPage(int page, bool switchMode)
    {
        try
        {
            // ★ v6.0：三页 = 多人(0) / 终极技能(1，也是多人) / 使命战场(2)
            page = (page < 0) ? 0 : (page > 2 ? 2 : page);
            if (pnlMP == null || pnlBR == null) return;
            int wantMode = (page == 2) ? 1 : 0;
            if (pnlUlt != null) pnlUlt.Visible = (page == 1);
            pnlMP.Visible = (page == 0);
            pnlBR.Visible = (page == 2);
            curPage = page;
            if (btnPage1 != null)
            {
                btnPage1.BackColor = (page == 0) ? Color.FromArgb(70, 130, 220) : SystemColors.Control;
                btnPage1.ForeColor = (page == 0) ? Color.White : SystemColors.ControlText;
            }
            if (btnPage2 != null)
            {
                btnPage2.BackColor = (page == 1) ? Color.FromArgb(70, 130, 220) : SystemColors.Control;
                btnPage2.ForeColor = (page == 1) ? Color.White : SystemColors.ControlText;
            }
            if (btnPage3 != null)
            {
                btnPage3.BackColor = (page == 2) ? Color.FromArgb(70, 130, 220) : SystemColors.Control;
                btnPage3.ForeColor = (page == 2) ? Color.White : SystemColors.ControlText;
            }
            if (switchMode && calibReady && gameMode != wantMode)
            {
                SwitchMode(wantMode);
                Log("（界面翻到第 " + (page + 1) + " 页 → " + (wantMode == 1 ? "使命战场" : "多人") + "模式）");
            }
        }
        catch { }
        AppearanceAfterShowPage();
    }

    /* 全屏 / 窗口 切换 */
    void ToggleFullScreen()
    {
        try
        {
            if (!fullScreenMode)
            {
                windowedBounds = Bounds;
                fullScreenMode = true;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;
            }
            else
            {
                fullScreenMode = false;
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = windowedBounds;
                WindowState = FormWindowState.Maximized;
            }
            LayoutPages();
        }
        catch (Exception ex) { Log("全屏切换失败: " + ex.Message); }
    }

    /* 音量改变：存盘加 500ms 防抖（拖滑条时不会每格都写文件） */

    void OnVolumeChanged(string kind)
    {
        if (kind == "mpkill") { ApplyModeToActiveIfNeeded(kind); MaybeWarmSounds(); UpdateSoundTitle(); }
        if (kind == "brmulti" || kind == "brkill") MaybeWarmSounds();
        try
        {
            string nm = kind == "mpkill" ? "多人·击杀音效" : kind == "brkill" ? "战场·击杀音效"
                      : kind == "brmulti" ? "战场·击倒音效" : kind == "icon" ? "破甲音效" : "图标2音乐";
            int vv = kind == "mpkill" ? mpKillVol : kind == "brkill" ? brKillVol
                   : kind == "brmulti" ? knockVol : kind == "icon" ? iconVol : icon2Vol;
            Log("♪ 音量已调整：" + nm + " = " + vv + "%");
            FlushLog();
            if (kind == "icon2") { try { if (wpfMusic != null) wpfMusic.Volume = icon2Vol / 100.0; } catch { } }
            if (volDeb == null)
            {
                volDeb = new Timer();
                volDeb.Interval = 500;
                volDeb.Tick += delegate { volDeb.Stop(); WriteConfig(); };
            }
            volDeb.Stop(); volDeb.Start();
        }
        catch { }
    }



Button MkBtn(string text, int x, int y, int w, EventHandler onClick)
    {
        
Button b = new Button();
        b.Text = text;
        b.SetBounds(x, y, w, 30);
        b.FlatStyle = FlatStyle.System;
        b.Click += onClick;
        
return b;
    
}
    
void AddNum(Control parent, string label, int x, int y, out NumericUpDown num, int min, int max)
    {
        
Label l = new Label();
        l.Text = label;
        l.SetBounds(x, y + 3, 84, 20);
        parent.Controls.Add(l);
        num = new NumericUpDown();
        num.SetBounds(x + 86, y, 66, 23);
        num.Minimum = min; num.Maximum = max; num.Increment = 1;
        calibNums.Add(num);      // 事件等界面同步完再挂，避免初始化过程误回写 
        parent.Controls.Add(num);
    
}
    
void BrowseInto(TextBox box, string kind = "")
    {
        
using (OpenFileDialog d = new OpenFileDialog())
        {
            d.Filter = "音频文件|*.wav;*.mp3;*.wma;*.m4a|所有文件|*.*";
            d.Title = "选择音效文件（选完立即生效，不用再点保存）";
            try { string cur = box.Text.Trim(); if (File.Exists(cur)) d.InitialDirectory = Path.GetDirectoryName(cur); } catch { }
            
if (d.ShowDialog(this) == DialogResult.OK) { box.Text = d.FileName; if (kind.Length > 0) ApplySoundChange(kind); }
        
}
    
}
    
void ApplyConfigToUI()
    {
        UpdateNudgeTargetLabel();
        // 界面同步期间禁止输入框自动生效。多人击杀和连杀共用一套设置。
        soundBoxSyncing = true;
        try { if (soundDeb != null) soundDeb.Stop(); } catch { }
        pendingSoundBox = null;
        /* ★ v5.0：两页各显示自己那一套（第一页=多人，第二页=使命战场），互不影响 */
        txtKill.Text = mpKillSound;
        SyncMpProgressUi();
        mpHeadshotBox.Text=mpHeadshotSound;
        mpHeadshotVolumeBox.Value=mpHeadshotVolume;
        SyncMpMedalUi();
        brHeadshotBox.Text=brHeadshotSound;
        brHeadshotVolumeBox.Value=brHeadshotVolume;
        if (txtBrKill != null) txtBrKill.Text = brKillSound;
        if (txtBrMulti != null) txtBrMulti.Text = knockSound;
        if (sldKill != null) sldKill.Value = Math.Max(0, Math.Min(100, mpKillVol));
        if (sldBrKill != null) sldBrKill.Value = Math.Max(0, Math.Min(100, brKillVol));
        if (sldBrMulti != null) sldBrMulti.Value = Math.Max(0, Math.Min(100, knockVol));
        if (sldIcon != null) sldIcon.Value = Math.Max(0, Math.Min(100, iconVol));
        if (sldIcon2 != null) sldIcon2.Value = Math.Max(0, Math.Min(100, icon2Vol));
        if (lblVolKill != null) lblVolKill.Text = mpKillVol + "%";
        if (lblVolBrKill != null) lblVolBrKill.Text = brKillVol + "%";
        if (lblVolBrMulti != null) lblVolBrMulti.Text = knockVol + "%";
        if (lblVolIcon != null) lblVolIcon.Text = iconVol + "%";
        if (lblVolIcon2 != null) lblVolIcon2.Text = icon2Vol + "%";
        if (numBrSample != null) numBrSample.Value = Math.Max(numBrSample.Minimum, Math.Min(numBrSample.Maximum, brSampleMs));
        /* ★ v5.6 三杀 BGM 同步到界面 */
        if (txtBgm != null) txtBgm.Text = bgmPath;
        if (sldBgm != null) sldBgm.Value = Math.Max(0, Math.Min(100, bgmVol));
        if (lblVolBgm != null) lblVolBgm.Text = bgmVol + "%";
        if (chkBgm != null) chkBgm.Checked = bgmEnabled;
        if (chkBgmLoop != null) chkBgmLoop.Checked = bgmLoop;
        if (chkBgmPauseAuto != null) chkBgmPauseAuto.Checked = bgmPauseAutoStart;   // ★ v7.1
        if (numBgmSec != null) numBgmSec.Value = Math.Max(numBgmSec.Minimum, Math.Min(numBgmSec.Maximum, bgmWindowSec));
        if (numBgmNeed != null) numBgmNeed.Value = Math.Max(numBgmNeed.Minimum, Math.Min(numBgmNeed.Maximum, bgmNeedKills));
        UpdateBgmLabel();
        UltApplyToUI();   // ★ v6.0 终极技能页同步
        
if (txtIcon != null) txtIcon.Text = iconSound;
        
if (chkIcon != null) chkIcon.Checked = iconEnabled;
        if (chkIcon2 != null) { chkIcon2.Checked = icon2Enabled; txtIcon2.Text = icon2Sound; }
        numSample.Value = Math.Max(numSample.Minimum, Math.Min(numSample.Maximum, mpSampleMs));
        chkSound.Checked = soundEnabled;
        chkOverlay.Checked = (overlay != null && overlay.Visible);
        
        SyncBoxChecks();
        UpdateSoundTitle();   // 标题上永远显示"每个模式正在用哪个音效文件"
        methodSyncing = true;
        try
        {
            if (radMark != null) { radMark.Checked = (killMethod == 0); radFeed.Checked = (killMethod == 1); radBoth.Checked = (killMethod == 2); }
            if (radBrMark != null) { radBrMark.Checked = (brKillMethod == 0); radBrFeed.Checked = (brKillMethod == 1); radBrBoth.Checked = (brKillMethod == 2); }
        }
        finally { methodSyncing = false; }
        UpdateMethodTitle();
        Control[] gi = Controls.Find("gIcon", true);
        if (gi.Length > 0)
        {
            gi[0].Enabled = true;
            gi[0].Text = "④ 破甲图标提示（出现破甲图标就播放音效 · 仅使命战场生效）";
        }
        Control[] gi2 = Controls.Find("gIcon2", true);
        if (gi2.Length > 0)
        {
            gi2[0].Enabled = true;
            gi2[0].Text = "⑤ 开局倒计时 BGM";
        }
        SyncCalibToUI();
        btnToggle.Text = enabled ? "⏸ 停止检测" : "▶ 开始检测";
        soundBoxSyncing = false;     // 界面同步结束，之后输入框的改动才允许"自动生效"
    
}
    
void SaveConfigFromUI()
    {
        killSound = txtKill.Text.Trim();
        multiSound = killSound;
        SAMPLE_MS = (int)numSample.Value;
        
if (txtIcon != null && txtIcon.Text.Trim().Length > 0) iconSound = txtIcon.Text.Trim();
        if (txtIcon2 != null && txtIcon2.Text.Trim().Length > 0) icon2Sound = txtIcon2.Text.Trim();
        if (chkIcon2 != null) icon2Enabled = chkIcon2.Checked;
        
if (chkIcon != null) iconEnabled = chkIcon.Checked;
        soundEnabled = chkSound.Checked;
        ApplyTickInterval();
        SetOverlay(chkOverlay.Checked);
        SaveActiveToMode();   // 界面上改的音效/框，存进当前模式那一套
        WriteConfig();
        
Log("配置已保存: 模式=" + (gameMode == 1 ? "使命战场" : "多人") + " 音效=" + killSound + " 采样=" + SAMPLE_MS + "ms");
        FlushLog();
        MessageBox.Show(this, "配置已保存！", "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
    
}

    void ToggleEnabled(object s, EventArgs e)
    {
        if(calibrationEditing)return;

        System.Threading.Interlocked.Exchange(ref battleResetRequested,1);

        enabled = !enabled;
        if(!enabled)StopModeAudio("停止检测");
        ResetDetectionState();
        btnToggle.Text = enabled ? "⏸ 停止检测" : "▶ 开始检测";
        
if (tray != null) tray.Text = "击杀音效助手 - " + (enabled ? "运行中" : "已停止");
        
Log("检测" + (enabled ? "已启动" : "已停止"));
        FlushLog();
    
}

    
void ToggleBox()
    {
        
bool show = !(calBoxesShown);
        SetBox(show);
        SyncBoxChecks();
        FlushLog();
    
}
    /* ★ v7.4 让"显示检测框"这两个勾选框（多人页④、战场页⑥）永远和屏幕上的框保持一致。
       只改勾选状态、不反过来再动框，所以不会互相触发、也不会打架。 */
    void SyncBoxChecks()
    {
        try
        {
            bool vis = (calBoxesShown);
            if (chkBox != null && chkBox.Checked != vis) chkBox.Checked = vis;
            if (chkBoxBR != null && chkBoxBR.Checked != vis) chkBoxBR.Checked = vis;
        }
        catch { }
    }
    
void HideToTray()
    {
        Hide();
        
if (tray != null)
        {
            tray.Visible = true;
            
try { tray.ShowBalloonTip(2500, "击杀音效助手", "程序已缩到托盘继续后台工作。\r\n双击托盘图标可重新打开窗口。", ToolTipIcon.Info); 
} 
catch { 
}
        
}
    
}
    
void ShowMain() { Show(); WindowState = FormWindowState.Normal; Activate(); 
}

    void Quit()
    {
        enabled=false;ultThreadRun=false;ultWake.Set();StopModeAudio("退出程序");
        DisposeMpKillAudio();
        if(mpMedalAudio!=null)mpMedalAudio.Dispose();
        if(battleKnockAudio!=null)battleKnockAudio.Dispose();
        if(battleKillAudio!=null)battleKillAudio.Dispose();
        if(battleHeadAudio!=null)battleHeadAudio.Dispose();
        markThreadRun=false;
        if(battleArmorAudio!=null)battleArmorAudio.Dispose();
        
Log("退出程序  本次共判定击杀 " + killCount + " 次");
        FlushLog();
        
if (tray != null) tray.Visible = false;
        
try { SetBox(false); 
} 
catch { 
}
        
if (boxForm != null) { 
try { boxForm.Close(); boxForm.Dispose(); 
} 
catch { 
} boxForm = null; 
}
        
if (overlay != null) overlay.Close();
        
try { PlaySound(null, IntPtr.Zero, 0); 
} 
catch { 
}
        Application.Exit();
    
}




    Icon MakeIcon()
    {
        
try
        {
            
Bitmap bmp = new Bitmap(32, 32);
            
using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.FillEllipse(new SolidBrush(Color.FromArgb(255, 205, 60)), 1, 1, 30, 30);
                g.DrawString("杀", new Font("Microsoft YaHei", 14f, FontStyle.Bold), Brushes.Black, 3, 5);
            
}
            
return Icon.FromHandle(bmp.GetHicon());
        
}
        
catch { 
return null; 
}
    
}
    
void SetupTray()
    {
        
try
        {
            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "击杀音效助手 - 运行中";
            tray.Visible = true;
            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("打开主窗口", delegate { ShowMain(); 
});
            // ★ v6.8.3 游戏里按 X 没反应时：用管理员权限重启（带反外挂的游戏多是管理员权限运行，会拦住低权限程序的键盘监听）
            menu.MenuItems.Add("🛡 以管理员身份重启（游戏里按按键没反应就点这个）", delegate { RestartAsAdmin(); });
            menu.MenuItems.Add("开始 / 停止检测", delegate { ToggleEnabled(null, null); 
});
            menu.MenuItems.Add("显示 / 隐藏检测框", delegate { ToggleBox(); 
});
            menu.MenuItems.Add("关闭检测框（框卡住时点这里）", delegate { SetBox(false); 
SyncBoxChecks(); FlushLog(); 
});
            menu.MenuItems.Add("📷 存下击杀栏各行的原图（击倒后按，给我分析用）", delegate { SaveFeedRowsNow("托盘"); 
});
            menu.MenuItems.Add("查看红底小人识别记录", delegate { KnockSelfTest(); 
});
            menu.MenuItems.Add("🎯 自动对齐击杀栏框（扫全屏找名字行）", delegate { AutoAlignFeedBox("托盘菜单"); 
});
            menu.MenuItems.Add("📷 拍一张带框的校准截图（独占全屏也能用）", delegate { SaveCalibShot("托盘菜单"); 
});
            menu.MenuItems.Add("暂停 / 继续 图标2音乐", delegate { ToggleIcon2Music(); });
            menu.MenuItems.Add("暂停 / 继续 三杀 BGM（Ctrl+Alt+B）", delegate { ToggleBgm(); });
            menu.MenuItems.Add("换三杀 BGM 歌曲…（多人模式）", delegate { ShowMain(); BrowseInto(txtBgm, "bgm"); });
            menu.MenuItems.Add("更换当前模式·击杀音效…（选完立即生效）", delegate { ShowMain(); BrowseInto(gameMode == 1 ? txtBrKill : txtKill, gameMode == 1 ? "brkill" : "mpkill"); });
            menu.MenuItems.Add("重置多人进阶音效计数（Ctrl+Alt+R）", delegate { ManualResetMpProgress("托盘菜单"); });
            menu.MenuItems.Add("试听当前模式击杀音效", delegate { if(gameMode==0 && mpKillSoundMode==1){int slot;lock(mpStateLock)slot=Math.Min(4,mpProgressCount);PreviewMpProgress(slot);}else PlaySoundFile(killSound, "试听·击杀音效", killVol); 
});
            menu.MenuItems.Add("核对击杀标记（读数写进日志）", delegate { ShowMain(); LogMarkerReading("·手动核对"); });
            menu.MenuItems.Add("打开输出文件夹", delegate { 
try { System.Diagnostics.Process.Start(outDir); 
} 
catch { 
} 
});
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("退出程序", delegate { Quit(); 
});
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate { ShowMain(); 
};
        
}
        
catch { 
}
    
}
    
void SetOverlay(bool show)
    {
        
try
        {
            
if (show)
            {
                
if (overlay == null || overlay.IsDisposed) overlay = new OverlayForm();
                overlay.Show(); overlay.BringToFront();
            
}
            
else if (overlay != null) overlay.Hide();
        
}
        
catch { 
}
    
}
    
    /* ==================== ★ v6.0 终极技能（多人模式专属）====================
     * 原理（不需要预先知道条的颜色/形状/半径，27 种终极技能各自标定一次即可）：
     *   ① 你在"充能满格"时点一次【标定满格】，程序把这一刻的检测框存成参考图 A
     *   ② 你在"技能用完/空"时点一次【标定空】，存成参考图 B
     *   ③ 之后每次检测把当前画面投影到 (A-B) 这条轴上：0% = 跟空一样，100% = 跟满一样
     *      → 得到"充能比例" 0~100%
     *   ④ 满格后一旦发现比例往下掉（掉幅≥开始判定幅度，连续 N 帧确认）→ 播台词 + 背景音乐
     *      释放中比例掉到 结束阈值 以下（连续 N 帧确认）→ 背景音乐停止
     * 每个终极技能各存一套参考图和两条音频（台词一句就结束 / 背景音乐循环到技能结束）。 */
    const int ULT_MAX = 27;
    bool ultEnabled = true;
    int ultSkillIndex = 1;                                  // 当前使用的终极技能编号 1..27
    string[] ultName = new string[ULT_MAX + 1];
    string[] ultVoice = new string[ULT_MAX + 1];            // 台词：一句就结束
    string[] ultMusic = new string[ULT_MAX + 1];            // 背景音乐：循环到技能结束
    int[] ultVoiceVol = new int[ULT_MAX + 1];
    int[] ultMusicVol = new int[ULT_MAX + 1];
    int[] ultLoop = new int[ULT_MAX + 1];                   // 1=循环
    int[] ultUse = new int[ULT_MAX + 1];                    // 1=这个技能启用了
    int ultX = 2418, ultY = 1132, ultW = 100, ultH = 96;    // 检测框（终极技能图标那圈条）
    int ultSampleMs = 100;                                  // 检测节拍（毫秒）
    int ultConfirm = 2;                                     // 连续几帧确认（防抖）
    double ultFullThr = 0.85;                               // 充能≥这个值 = 满格待放
    double ultEndThr = 0.15;                                // 充能≤这个值 = 技能结束
    double ultDropThr = 0.10;                               // 从满格掉这么多 = 开始释放
    int ultMaxRunMs = 23000;                                // ★ v6.8.4 按你的要求：23 秒兜底（超过就强停）
    // 运行时状态
    Bitmap ultBuf; Graphics ultG;
    Bitmap ultRefFull, ultRefEmpty;
    byte[] ultFullPx, ultEmptyPx;
    bool[] ultMask;
    double[] ultDot;
    double ultDotSum; int ultMaskN;
    bool ultArmed = false, ultRunning = false;
    int ultRunStart = 0, ultLastTick = 0, ultDropFrames = 0, ultEndFrames = 0, ultLastEventAt = 0;
    double ultLastLogged = -1; int ultLastLogAt = 0; int ultAudioCheckAt = 0; int ultNoCalibLogAt = 0;
    bool ultKeyLatched = false; int ultKeyLastAt = 0;       // ★ v6.6 按键去抖：同一次按住只算一次
    byte[] ultRunStartPx;                                   // ★ v6.7 开播那一刻的画面（判断"条走完了"用自己的起点比，最可靠）
    double ultFrameMovePct;                                 // ★ v6.8 与上一帧比"变化像素百分比"（按整框算）
    int ultWarmFull = -1, ultWarmEmpty = -1;                // ★ v6.8 满格/空参考里"饱和红橙"像素数（那圈充能条）
    // ★ v6.8.4 按你的新要求：不再判断"条在不在走"，只认【按了X】+【你死了】+【能量走光】+【23 秒兜底】。
    //   "能量走光"用一个不需要标定图的指标：框里"发亮的暖色像素"（那圈充能条亮着的时候很多，走空了就没了）
    //   以及整框平均亮度，两者都和"开播那一刻"比。
    byte[] ultRunStartPx2;                                  // 开播那一刻的原始像素（用于算亮度/亮点基准）
    double ultRunStartLum = -1; int ultRunStartRing = -1;
    int ultEmptyFrames = 0;
    double ultRingKeepRatio = 0.30;                         // 亮点降到开播时的 30% 以下 = 能量走光了
    long mkGapSum = 0; int mkGapN = 0, mkGapMax = 0;
    long capSum = 0; int capN = 0, capMax = 0;              // ★ v6.9.2 抓屏耗时统计（看 OBS 有没有拖慢它）
    double capSlowThrMs = 12.0;                             // ★ v6.9.2 抓屏平均超过这个毫秒数 = 有人在抢画面（录屏）→ 让路
    volatile bool capSlowMode = false;                      // ★ v6.9.2 抓屏变慢 → 终极技能自动让路
    int capSlowLogAt = 0;      // ★ v6.9.1 红叉循环间隔统计（看响应有没有变慢）
    double ultIconPresentThr = 0.45;                        // ★ v6.9 与任一参考的差异 ≤ 这个值 = 图标还在（开镜会看不到图标）
    int ultIconGoneLogAt = 0;
    int ultStopVoiceOnEnd = 1;                              // ★ v6.8.5 技能结束时要不要连台词一起停（默认停）
    double ultLumDropMin = 0.18;                            // 亮度至少掉了这么多，才允许"不再下降=走光"这条判据生效
    int ultRunLogAt = 0; double ultLastRing = -1, ultLastLum = -1;
    double ultMinLum = -1; int ultPlateauFrames = 0;      // v6.8.4 开播以来最低亮度 + 亮度不再下降的连续帧数
    double ultCharge = -1;                                  // 最近一次充能比例（-1 = 没标定）
    System.Windows.Media.MediaPlayer ultVoicePlayer, ultMusicPlayer;

    /* ★ v6.0 清理音频路径：手改 config、或连续选文件时，很容易把两条路径粘在一起
     *   （例如 "D:\a.wavD:\b.mp3"）—— 这种情况文件不存在、音频不响，而且极难看出原因。
     *   这里把可能存在的几条路径都拆出来试，取"确实存在"的那条；一条都不存在就原样返回（绝不乱改你的设置）。 */
    string CleanUltPath(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        raw = raw.Trim();
        if (File.Exists(raw)) return raw;
        try
        {
            // 找出所有 "X:\" 的位置（被吞掉盘符的那种也能分出来）
            List<int> pos = new List<int>();
            for (int i = 0; i + 2 < raw.Length; i++)
                if (char.IsLetter(raw[i]) && raw[i + 1] == ':' && raw[i + 2] == '\\') pos.Add(i);
            List<string> cands = new List<string>();
            cands.Add(raw);
            for (int i = 0; i < pos.Count; i++)
            {
                if (pos[i] > 0) cands.Add(raw.Substring(pos[i]));                    // 从第二个盘符开始
                if (i + 1 < pos.Count)
                {
                    int len = pos[i + 1] - pos[i];
                    cands.Add(raw.Substring(pos[i], Math.Max(1, len - 1)));          // 去掉被吞进去的那个盘符字母
                    cands.Add(raw.Substring(pos[i], len));
                }
            }
            string bestExists = "", bestAny = "";
            foreach (string c0 in cands)
            {
                string t = c0.Trim();
                if (t.Length == 0) continue;
                if (!File.Exists(t) && t.EndsWith(".")) t = t.TrimEnd('.');
                if (t.Length > bestAny.Length) bestAny = t;
                if (File.Exists(t) && t.Length > bestExists.Length) bestExists = t;
            }
            if (bestExists.Length > 0 && bestExists != raw)
            {
                Log("⚠ 终极技能音频路径看起来是两条粘在一起了：" + raw);
                Log("   已自动改用其中确实存在的那一条：" + bestExists + "（建议在 config.ini 或界面里把这一项只留一条路径）");
                return bestExists;
            }
            if (bestExists.Length == 0)
                Log("⚠ 终极技能音频路径不存在，也没能从里面拆出一条存在的：" + raw + "   →  请在界面上点【浏览…】重新选一次");
            return raw;      // 拆不出来就原样返回，绝不把你的设置改坏
        }
        catch { }
        return raw;
    }

    /* 音频文件状态文字：一眼看出"设没设、文件在不在" */
    bool FullValid() { return ultMeasuredFull >= 0.6; }
    bool EmptyValid() { return ultMeasuredEmpty >= 0 && ultMeasuredEmpty <= 0.4; }
    string UltFileState(int k)
    {
        string m = ultMusic[k];
        string sm = string.IsNullOrEmpty(m) ? "没设" : (File.Exists(m) ? "✔" : "✘文件不存在");
        string[] vl = SplitVoiceList(ultVoice[k]);
        string sv;
        if (vl.Length == 0) sv = "没设";
        else
        {
            int miss = 0;
            for (int i = 0; i < vl.Length; i++) if (!File.Exists(vl[i])) miss++;
            sv = vl.Length + "条" + (miss == 0 ? "✔" : "（" + miss + "条文件不存在）");
            if (vl.Length > 1) sv += "·" + VoiceModeName(k);
        }
        return "台词=" + sv + "   音乐=" + sm;
    }

    /* ==================== ★ v7.1 多条台词（固定选一条 / 每次随机 / 按顺序轮换）====================
     *  存储：终极技能N_台词=D:\a.mp3|D:\b.mp3|D:\c.mp3   （用竖线分隔；只写一条时就是老格式，完全兼容）
     *  模式：终极技能N_台词模式=固定 / 随机 / 顺序
     *        固定时用 终极技能N_台词选第几条=N（1 起，界面点【选定为固定】就会写）
     *  播放时只挑一条播（和老行为一样：放技能时播一次），所以不影响台词时长/停止逻辑。 */
    readonly int[] ultVoiceMode = new int[ULT_MAX + 1];    // 0=固定 1=随机 2=顺序
    readonly int[] ultVoicePick = new int[ULT_MAX + 1];    // 固定模式下播第几条（1 起）
    readonly int[] ultVoiceNext = new int[ULT_MAX + 1];    // 顺序模式下的轮换指针
    readonly Random ultRnd = new Random();
    const int VOICE_MAX = 20;                              // 每个技能最多配这么多条

    string VoiceModeName(int k)
    {
        int m = (k >= 1 && k <= ULT_MAX) ? ultVoiceMode[k] : 0;
        return m == 1 ? "随机" : (m == 2 ? "顺序" : "固定第" + Math.Max(1, ultVoicePick[k]) + "条");
    }

    /* 把配置里的一串路径拆成数组（兼容：空、单条、竖线分隔、换行分隔；顺带做路径粘连自动修复） */
    string[] SplitVoiceList(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return new string[0];
        List<string> list = new List<string>();
        string[] parts = raw.Split(new char[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length && list.Count < VOICE_MAX; i++)
        {
            string p = CleanUltPath(parts[i].Trim());
            if (!string.IsNullOrEmpty(p) && !list.Contains(p)) list.Add(p);
        }
        return list.ToArray();
    }

    int VoiceCount(int k) { return SplitVoiceList(ultVoice[k]).Length; }

    /* 挑一条来播：返回路径；num1 = 这是第几条（1 起，用于日志/界面） */
    string PickVoicePath(int k, out int num1, out int total)
    {
        num1 = 0;
        string[] list = SplitVoiceList(ultVoice[k]);
        total = list.Length;
        if (list.Length == 0) return "";
        int n = list.Length, idx;
        if (n == 1) idx = 0;
        else if (ultVoiceMode[k] == 1) idx = ultRnd.Next(n);                                  // 随机
        else if (ultVoiceMode[k] == 2) { idx = ((ultVoiceNext[k] % n) + n) % n; ultVoiceNext[k] = idx + 1; }   // 顺序
        else idx = Math.Max(0, Math.Min(n - 1, ultVoicePick[k] - 1));                          // 固定
        num1 = idx + 1;
        return list[idx];
    }

    /* 顺序/随机模式下"过滤掉文件不存在的"再挑，免得随机到一条不存在的导致没声 */
    string PickVoicePathValid(int k, out int num1, out int total)
    {
        string[] all = SplitVoiceList(ultVoice[k]);
        total = all.Length;
        num1 = 0;
        if (all.Length == 0) return "";
        List<string> ok = new List<string>();
        for (int i = 0; i < all.Length; i++) if (File.Exists(all[i])) ok.Add(all[i]);
        if (ok.Count == 0) return all[0];                       // 全都不存在 → 返回第一条（日志里会提示文件不存在）
        if (ultVoiceMode[k] == 0 && ultVoicePick[k] >= 1 && ultVoicePick[k] <= all.Length)
        {
            string fixedPath = all[ultVoicePick[k] - 1];
            num1 = ultVoicePick[k];
            return fixedPath;                                   // 固定模式：就播你选的那条（不存在也如实播、日志会报）
        }
        string p;
        if (ok.Count == 1) { p = ok[0]; }
        else if (ultVoiceMode[k] == 1) p = ok[ultRnd.Next(ok.Count)];
        else { p = ok[ultVoiceNext[k] % ok.Count]; ultVoiceNext[k] = (ultVoiceNext[k] + 1) % ok.Count; }
        for (int i = 0; i < all.Length; i++) if (all[i] == p) { num1 = i + 1; break; }
        return p;
    }
    string UltDir() { return Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "终极技能模板"); }

    string UltRefPath(int skill,bool full)
    {return Path.Combine(UltSkillDir(skill),full?"满格.png":"空.png");}
    string UltSkillDir(int skill)
    {return Path.Combine(UltDir(),"技能"+Math.Max(1,Math.Min(ULT_MAX,skill)).ToString("00"));}
    string LegacyUltRefPath(int skill,bool full)
    {return Path.Combine(UltDir(),"技能"+skill.ToString("00")+(full?"_满格.png":"_空.png"));}
    void MigrateUltReferences(int skill)
    {
        foreach(bool full in new[]{true,false})
        {
            string legacy=LegacyUltRefPath(skill,full),current=UltRefPath(skill,full);
            if(!File.Exists(current) && File.Exists(legacy))
            {Directory.CreateDirectory(UltSkillDir(skill));File.Copy(legacy,current,false);Log("[技能模板v10.12] 已复制旧版参考到 "+current);}
        }
    }
    void DeleteUltReferenceFiles(int skill)
    {
        foreach(bool full in new[]{true,false})
        foreach(string path in new[]{UltRefPath(skill,full),LegacyUltRefPath(skill,full)})
        if(File.Exists(path))File.Delete(path);
    }


    /* 把 Bitmap 读成连续 BGR 字节（LockBits，比 GetPixel 快几十倍） */

    unsafe byte[] ReadRgb(Bitmap bmp)
    {
        if (bmp == null) return null;
        int w = bmp.Width, h = bmp.Height;
        byte[] dst = new byte[w * h * 3];
        BitmapData bd = null;
        try
        {
            bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte* p = (byte*)bd.Scan0;
            for (int y = 0; y < h; y++)
            {
                byte* row = p + (long)y * bd.Stride;
                for (int x = 0; x < w; x++)
                {
                    dst[(y * w + x) * 3] = row[x * 3];
                    dst[(y * w + x) * 3 + 1] = row[x * 3 + 1];
                    dst[(y * w + x) * 3 + 2] = row[x * 3 + 2];
                }
            }
        }
        catch { throw; }
        finally { if (bd != null) { try { bmp.UnlockBits(bd); } catch { } } }
        return dst;
    }


    /* ★ v6.8 数一数"饱和的红色/橙色"像素有多少个 —— 终极技能那圈充能条就是这种颜色。
     *   用途：① 标定时检查"是不是真的框到了那条充能条" ② 每 5 秒的诊断行里带上这个数，
     *   你我都能一眼看出"框里到底有没有那条红条"，比看百分比直观得多。 */

    int WarmPixels(byte[] px)
    {
        if (px == null) return -1;
        int n = px.Length / 3, c = 0;
        for (int i = 0; i < n; i++)
        {
            int r = px[i * 3 + 2], g = px[i * 3 + 1], b = px[i * 3];
            if (r > 120 && r >= g * .8 && r - b > 35) c++;
        }
        return c;
    }



    /* ★ v6.8.4 框里"发亮的暖色像素"个数 = 那圈充能条亮着的部分（满格时最多，走空了就几乎为 0）。
     *   为什么用这个：它不需要标定图，也不怕背后战场在变 —— 我们只看"和开播那一刻比，亮点是不是掉光了"。 */

    int RingPixels(byte[] px)
    {
        if (px == null) return -1;
        int n = px.Length / 3, c = 0;
        for (int i = 0; i < n; i++)
        {
            int r = px[i * 3 + 2], g = px[i * 3 + 1], b = px[i * 3];
            double y = 0.299 * r + 0.587 * g + 0.114 * b;
            if (y > 165 && (r - b) > 25) c++;               // 亮 + 偏暖（黄/金/橙/白亮）都算
        }
        return c;
    }

    double MeanLumOf(byte[] px)
    {
        if (px == null) return -1;
        int n = px.Length / 3;
        if (n <= 0) return -1;
        double s = 0;
        for (int i = 0; i < n; i++) s += 0.114 * px[i * 3] + 0.587 * px[i * 3 + 1] + 0.299 * px[i * 3 + 2];
        return s / n;
    }


    /* 读 PNG 但【不锁文件】。
     *   坑：Image.FromFile 会一直占用文件句柄（直到 Dispose），于是"程序自己已经加载过这张参考图"
     *   就再也保存不进同一个路径 —— 报错就是那句莫名其妙的「GDI+ 中发生一般性错误」，
     *   现象是"重新标定 / 自动学习存盘全都没反应"（实测日志里连报三次）。
     *   改成先读进内存再解码，句柄立刻释放，之后随时可以覆盖保存。 */
    Bitmap LoadPngNoLock(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        using (MemoryStream ms = new MemoryStream(b, 0, b.Length, false, true))
        using (Image img = Image.FromStream(ms))
            return new Bitmap(img, img.Width, img.Height);   // 复制一份，脱离文件句柄
    }

    /* 重新装载当前技能的参考图，算出"变化像素掩码"和投影轴 */

    void ReloadUltRefsCore()
    {
        try
        {
            MigrateUltReferences(ultSkillIndex);
            if (ultRefFull != null) { try { ultRefFull.Dispose(); } catch { } ultRefFull = null; }
            if (ultRefEmpty != null) { try { ultRefEmpty.Dispose(); } catch { } ultRefEmpty = null; }
            ultFullPx = ultEmptyPx = null; ultMask = null; ultDot = null; ultMaskN = 0; ultDotSum = 0;
            string pf = UltRefPath(ultSkillIndex, true), pe = UltRefPath(ultSkillIndex, false);
            bool hf = File.Exists(pf), he = File.Exists(pe);
            if (!hf && !he)
            {
                ultCharge = -1; ultArmed = false; ultRunning = false;
                Log("· 终极技能 #" + ultSkillIndex + " 还没标定 —— 请先标定："
                    + "能量满时按 Ctrl+Alt+F1 记住【满格】；"
                    + "技能用空后可按 Ctrl+Alt+F2 记住【空】。参考图会保存，下次直接可用。"
                    + "想手动标定也行：满格时按 Ctrl+Alt+F1（或 Ctrl+Shift+1），用完后按 Ctrl+Alt+F2（或 Ctrl+Shift+2）");
                return;
            }
            // ★ v6.7 只存了一张就先按一张用（以前要求两张都有才加载 → 存了满格也白存，开机又得重学）
            if (hf)
            {
                ultRefFull = LoadPngNoLock(pf);          // ★ v6.8 不锁文件（否则以后存不进去）
                ultW = ultRefFull.Width; ultH = ultRefFull.Height;
                ultFullPx = ReadRgb(ultRefFull);
            }
            if (he)
            {
                ultRefEmpty = LoadPngNoLock(pe);         // ★ v6.8 同上
                if (ultFullPx == null) { ultW = ultRefEmpty.Width; ultH = ultRefEmpty.Height; }
                else if (ultRefEmpty.Width != ultW || ultRefEmpty.Height != ultH)
                {
                    Log("⚠ 满格图和空图尺寸不一样（" + ultW + "x" + ultH + " vs " + ultRefEmpty.Width + "x" + ultRefEmpty.Height + "）→ 这次只用满格图，建议重新标定一次");
                    try { ultRefEmpty.Dispose(); } catch { }
                    ultRefEmpty = null;
                }
                if (ultRefEmpty != null) ultEmptyPx = ReadRgb(ultRefEmpty);
            }
            int n = ultW * ultH;
            ultMask = new bool[n]; ultDot = new double[n];
            if (ultFullPx == null || ultEmptyPx == null)
            {
                for (int i = 0; i < n; i++) { ultMask[i] = true; ultDot[i] = 1; }
                ultMaskN = n; ultDotSum = n;
                Log("（已载入" + (hf ? "满格" : "") + (he ? (hf ? " + 空" : "空") : "") + "参考：技能" + ultSkillIndex.ToString("00") + "，" + ultW + "x" + ultH
                    + (ultEmptyPx == null ? "；使用满格能量环模式；可在用空后按 Ctrl+Alt+F2 补空参考" : "；两张都齐了") + "）");
                return;
            }
            int cnt = 0; double sum = 0;
            for (int i = 0; i < n; i++)
            {
                int dr = ultFullPx[i * 3] - ultEmptyPx[i * 3];
                int dg = ultFullPx[i * 3 + 1] - ultEmptyPx[i * 3 + 1];
                int db = ultFullPx[i * 3 + 2] - ultEmptyPx[i * 3 + 2];
                if (Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db) > 60)
                {
                    ultMask[i] = true; cnt++;
                    ultDot[i] = dr * dr + dg * dg + db * db; sum += ultDot[i];
                }
            }
            ultMaskN = cnt; ultDotSum = sum;
            double ratio = (double)cnt / Math.Max(1, n);
            if (ratio > 0.6)
                Log("⚠ 提醒：两次标定的画面差异过大（" + (ratio * 100).ToString("0") + "% 的像素都不一样）——"
                    + "这通常意味着其中一张不是游戏画面（例如点界面按钮时游戏被切到后台了），或者两张的背景/视角完全不同。"
                    + "建议：回到游戏里，满格时按 Ctrl+Alt+F1、用完时按 Ctrl+Alt+F2 各标一次（快捷键不会让游戏失去焦点）。");
            // ★ v6.8 检查"框里到底有没有那圈发亮的充能条"
            ultWarmFull = WarmPixels(ultFullPx); ultWarmEmpty = WarmPixels(ultEmptyPx);
            if (ultWarmFull >= 0 && ultWarmFull < 30)
                Log("⚠ 提醒：满格参考里几乎没有明显的【红/橙色充能条】（只有 " + ultWarmFull + " 个这样的像素）——"
                    + "框可能没套在终极技能图标那圈条上。建议勾上【在屏幕上显示这个框】看一眼青色框到底套住了什么。");
            else if (ultWarmFull >= 0 && ultWarmEmpty >= 0 && ultWarmFull <= ultWarmEmpty + 10)
                Log("⚠ 提醒：满格图里的红条数（" + ultWarmFull + "）和空图（" + ultWarmEmpty + "）差不多 —— 可能满格和空标反了，或者框没对准那圈条。");
            // ★ 自查：万一把"走条中"当成"满格"标定了（两张图点反），满格参考通常会比空参考更暗 → 提醒一下
            if (cnt >= 30)
            {
                double lf = 0, le = 0;
                for (int q = 0; q < n; q++) { lf += (ultFullPx[q * 3] * 3 + ultFullPx[q * 3 + 1] * 6 + ultFullPx[q * 3 + 2]) / 10.0; le += (ultEmptyPx[q * 3] * 3 + ultEmptyPx[q * 3 + 1] * 6 + ultEmptyPx[q * 3 + 2]) / 10.0; }
                lf /= n; le /= n;
                if (lf < le) Log("⚠ 提醒：这次的【满格】参考比【空】参考还暗（一般满格时更亮，因为那一圈是亮着的）。"
                    + "  如果你标定时点反了（在走条中时点了〔标定满格〕），请重新标定：满格时点①、用完时点②。");
            }
            Log("终极技能 #" + ultSkillIndex + (ultName[ultSkillIndex].Length > 0 ? "（" + ultName[ultSkillIndex] + "）" : "")
                + " 参考图已载入: " + ultW + "x" + ultH + "  变化像素=" + cnt + " (" + (100.0 * cnt / Math.Max(1, n)).ToString("0.0") + "%)"
                + (cnt < 30 ? "  ⚠ 太少，标定可能无效，请重新标定" : ""));
        }
        catch (Exception ex) { ultCharge = -1; Log("⚠ 终极技能参考图载入失败: " + ex.Message); }
    }

    void ReloadUltRefs(){lock(ultStateLock){ReloadUltRefsCore();RebuildUltHud();}}


    /* 当前帧的充能比例（0~1）；没标定返回 -1 */
    double UltMeasureCharge(Bitmap cur)
    {
        if (ultMaskN < 30 || ultMask == null || ultDotSum <= 0 || cur == null) return -1;
        if (ultFullPx == null || ultEmptyPx == null) return -1;   // ★ v6.5 两张参考图缺一不可（否则空引用会让整个检测停摆）
        if (cur.Width != ultW || cur.Height != ultH) return -1;
        byte[] now = ReadRgb(cur);
        if (now == null) return -1;
        int n = ultW * ultH;
        double wsum = 0, vsum = 0;
        for (int i = 0; i < n; i++)
        {
            if (!ultMask[i]) continue;
            int vr = now[i * 3] - ultEmptyPx[i * 3];
            int vg = now[i * 3 + 1] - ultEmptyPx[i * 3 + 1];
            int vb = now[i * 3 + 2] - ultEmptyPx[i * 3 + 2];
            int dr = ultFullPx[i * 3] - ultEmptyPx[i * 3];
            int dg = ultFullPx[i * 3 + 1] - ultEmptyPx[i * 3 + 1];
            int db = ultFullPx[i * 3 + 2] - ultEmptyPx[i * 3 + 2];
            double s = (vr * dr + vg * dg + vb * db) / ultDot[i];
            if (s < 0) s = 0; else if (s > 1) s = 1;
            vsum += s * ultDot[i]; wsum += ultDot[i];
        }
        return wsum <= 0 ? -1 : vsum / wsum;
    }

    /* ★ v6.0 标定终极技能：fromUi=true 表示是"点界面按钮"触发的 ——
     *   那种情况下程序窗口正盖在游戏上面，直接抓屏会把程序自己抓进去，
     *   所以先把窗口缩到托盘、等游戏回到最前，再抓；抓完再把窗口恢复。 */

    void UltCalibrate(bool full,bool fromUi)
    {
        bool hidden=false;
        try
        {
            if(gameMode!=0){Log("终极技能标定只用于多人模式");return;}
            if(fromUi){HideToTray();hidden=true;Application.DoEvents();System.Threading.Thread.Sleep(600);}
            if(!MultiplayerAllowed()){Log("标定取消：请让游戏处于前台");return;}
            EndUltRun("手动标定",true);
            Bitmap raw=null;Graphics graphics=null;
            try
            {
                using(Bitmap image=CaptureReference(CalUltRect(),ultW,ultH,ref raw,ref graphics))
                {
                    if(!LooksLikeGameContent(image,"手动标定"))return;
                    byte[] pixels=ReadRgb(image);
                    UltHudModel candidate=new UltHudModel(full?pixels:ultFullPx,full?null:pixels,ultW,ultH);
                    if(candidate.EnergyPixels<24 || candidate.EdgeCount<12){Log("标定取消：图标/能量环特征不足，请核对检测框");return;}
                    Directory.CreateDirectory(UltSkillDir(ultSkillIndex));image.Save(UltRefPath(ultSkillIndex,full),ImageFormat.Png);
                }
            }
            finally{if(graphics!=null)graphics.Dispose();if(raw!=null)raw.Dispose();}
            ReloadUltRefs();templateSignature=CurrentTemplateSignature();ultSuspended=false;Log("已保存技能"+ultSkillIndex+"的"+(full?"满格":"空能量")+"参考");FlushLog();
        }
        catch(Exception ex){Log("标定失败："+ex.Message);}
        finally{if(hidden)ShowMain();}
    }



    /* ★ v6.0 终极技能：防乱触发的两道硬保护 + 暂停开关
     *   背景：如果标定参考图和实际画面不一致（例如标错了、或标的是别的画面），
     *         算出来的"充能%"就会乱跳（实测见过 53%→100%→91%→55%），
     *         于是每 0.2 秒就"开始释放"一次 —— 听感就是音乐台词一直响、按停止也没用（马上又被触发）。
     *   保护①：满格必须"读数稳定"才算待命（最近 6 帧波动 ≤ 稳定容差，默认 10%）
     *   保护②：连续 5 帧都 ≥ 满格阈值 才武装（噪声很难连续稳定在高位）
     *   另外给一个"暂停"开关：停止之后不会被自动重新触发，直到你恢复。 */
    bool ultSuspended = false;                 // true = 暂停自动播放（全部停止后进入这个状态）
    double ultStableTol = 0.10;                // 允许的帧间波动（0.10 = 10%）
    int ultFullFrames = 0;                     // 连续几帧判为"满格"
    int ultStillFrames = 0;                    // 画面连续静止几帧（技能放完后用它判断"条走完了"）
    byte[] ultPrevFramePx;                      // 上一帧画面（用来判断"画面在不在动"）
    double ultDiffFullThr = 0.06;              // 与满格图的"变化像素比例"≤这个值 = 满格（v6.8）
    double ultDiffMoveThr = 0.25;              // 满格后差异≥这个值 = 条开始动了 → 播
    double ultDiffEmptyThr = 0.03;             // 与空图的"变化像素比例"≤这个值 = 没能量了 → 停（v6.8）
    double ultJumpTol = 0.15;                  // 单帧最多允许变化多少（0.15=15%）；超过就当成噪声，不触发
    int ultArmNeed = 5;                        // 连续多少帧达标才武装
    readonly double[] ultHist = new double[6];
    int ultHistN = 0;
    int ultPauseLogAt = 0;
    int ultNoiseLogAt = 0;
    int ultErrLogAt = 0;
    int ultArmFrames = 0; bool ultArmedLogged = false;

    /* 把这次的充能读数推进历史，返回最近几帧的波动幅度（最大-最小） */
    double UltPushHist(double c)
    {
        for (int i = ultHist.Length - 1; i > 0; i--) ultHist[i] = ultHist[i - 1];
        ultHist[0] = c;
        if (ultHistN < ultHist.Length) ultHistN++;
        double mn = 1.0, mx = 0.0;
        for (int i = 0; i < ultHistN; i++) { if (ultHist[i] < mn) mn = ultHist[i]; if (ultHist[i] > mx) mx = ultHist[i]; }
        return mx - mn;
    }

    void ResetUltHist() { ultHistN = 0; for (int i = 0; i < ultHist.Length; i++) ultHist[i] = 0; }

    /* 暂停 / 恢复自动播放（界面上"全部停止"会进入暂停；也可以按 Ctrl+Alt+F3） */
    /* ★ v6.3 屏幕提示：按了键就在屏幕上弹一下，让你立刻知道生效没有 */
    void ShowToast(string text)
    {
        try
        {
            if (InvokeRequired) { BeginInvoke((MethodInvoker)delegate { ShowToast(text); }); return; }
            ToastForm tf = new ToastForm(text, 110);
            tf.Show();
        }
        catch { }
    }

    /* 暂停/恢复：暂停时【立刻把正在播的两条音频停掉】并提示（以前只停"自动播放"，所以你还听得到声音） */
    void SetUltSuspended(bool suspend)
    {
        ultSuspended = suspend;
        if (suspend)
        {
            ultRunning = false; ultArmed = false; ResetUltHist();
            StopUltAudioNow("你按了暂停");                        // ★ v6.3 关键修复：暂停就把正在响的也停掉
            Log("⏸ 终极技能已暂停：两条音频已静音，且不会再自动播（恢复：点【▶ 恢复自动播放】或再按一次暂停键）");
            ShowToast("⏸ 终极技能已暂停（音乐/台词已静音）");
        }
        else
        {
            ResetUltHist();
            ultRunning = false; ultArmed = false;
            Log("▶ 终极技能已恢复自动播放");
            ShowToast("▶ 终极技能已恢复自动播放");
        }
        FlushLog();
        UpdateUltLabel();
    }

    void StopUltAudioNow(string why)
    {
        // ★ v6.8.5 走统一的"界面线程全停"，并且停止后会做一次"到底停没停"的自检
        StopUltAudioAll(why, true);
        Log("⏹ 终极技能两条音频已停止（" + why + "）");
        FlushLog();
    }

    /* ★ v6.8.4 音量变化写进日志（连"正在播的播放器现在是多少"一起写）——
     *   这样"调了音量没反应"这种事一眼就能看出是哪一环没生效。 */
    void LogUltVolume(string which, int vol)
    {
        // ★ v6.8.5 读播放器音量也必须回到界面线程（跨线程读会抛异常 → 以前这里会写"读不到"）
        OnUi(delegate ()
        {
            string live = "还没有播放器";
            try
            {
                System.Windows.Media.MediaPlayer mp = (which == "台词") ? ultVoicePlayer : ultMusicPlayer;
                if (mp != null) live = (mp.Volume * 100).ToString("0") + "%";
            }
            catch (Exception ex) { live = "读不到(" + ex.GetType().Name + ")"; }
            Log("♪ 终极技能 #" + ultSkillIndex + " " + which + "音量 → " + vol + "%（正在播的那个播放器现在是 " + live + "）");
            FlushLog();
        });
    }
    /* 检测线程按节拍调用（内部节流） */
    /* ==================== ★ v6.2 终极技能诊断（为了"看得见"到底框到了什么）==================== */
    int ultDiagAt = 0, ultShotAt = 0;
    double ultWinMin = 2, ultWinMax = -1; int ultWinN = 0;
    double ultMeasuredFull = -1, ultMeasuredEmpty = -1;   // 标定时实测到的充能值（用来自动校准阈值）
    double ultMaxSeen = -1; int ultMaxSeenAt = 0, ultAdaptLogAt = 0;   // 最近稳定读数的最高值 + 自适应提示节流

    /* 把"检测框里的画面"存成 PNG 到输出文件夹（局内按 Ctrl+Alt+F4 也能存） */

    void SaveUltShot(string tag)
    {
        try
        {
            byte[] pixels=ultLatestPx;if(pixels==null)return;Directory.CreateDirectory(outDir);
            if(saveDebugImgs)using(Bitmap image=PxToBitmap(pixels))image.Save(Path.Combine(outDir,"终极技能框_"+tag+"_"+DateTime.Now.ToString("HHmmss")+".png"),ImageFormat.Png);
        }
        catch(Exception ex){Log("保存技能截图失败："+ex.Message);}
    }


    /* 每 5 秒一行诊断：把"读数范围 / 阈值 / 为什么没触发"写清楚，不触发时一眼能看出卡在哪 */

    void UltDiagLine(int now)
    {if(unchecked(now-ultDiagAt)<5000)return;ultDiagAt=now;Log("[技能v10.4] "+UltStateText());}

    /* ==================== ★ v6.4 按你的做法：只看三个状态 ====================
     *   满格 / 条在动（不关心走到哪） / 没能量
     *   做法：把当前画面分别和【满格参考图】【空参考图】对比，看"差多少"：
     *     · 和满格图几乎一样            → 满格（待命）
     *     · 满格之后和满格图明显不一样  → 技能放出去了（条在走）→ 播台词+音乐
     *     · 和空图几乎一样              → 没能量了 → 停音乐
     *   另外：技能播放期间你被打死 → 也停（用击杀栏"我的名字在右边"来判）。 */

    /* 当前画面 vs 参考图的差异度（0=一模一样，1=完全不同）
     *   算了两种：全图差异、以及"只在会变化的那块（掩码）上的差异"。
     *   掩码不含背景，判定用掩码版更干净；全图版写日志用。 */
    double UltDiffTo(Bitmap cur, byte[] refPx, bool maskOnly)
    {
        if (cur == null || refPx == null) return -1;
        if (cur.Width != ultW || cur.Height != ultH) return -1;
        byte[] now = ReadRgb(cur);
        if (now == null) return -1;
        int n = ultW * ultH;
        double sum = 0; int cnt = 0;
        for (int i = 0; i < n; i++)
        {
            if (maskOnly && (ultMask == null || !ultMask[i])) continue;
            int d = Math.Abs(now[i * 3] - refPx[i * 3])
                  + Math.Abs(now[i * 3 + 1] - refPx[i * 3 + 1])
                  + Math.Abs(now[i * 3 + 2] - refPx[i * 3 + 2]);
            sum += d; cnt++;
        }
        return cnt == 0 ? -1 : sum / cnt / 765.0;
    }

    /* 用"差异法"判定状态：返回 true 表示这一帧画面和满格图一致 */
    double ultDiffFullMask = -1, ultDiffEmptyMask = -1, ultDiffFullAll = -1, ultDiffEmptyAll = -1;

    void UltTick(int now,bool urgent) { UltTickFixed(now,urgent); }


    /* ★ v6.9 "终极技能图标还在不在"（你说游戏开镜会把图标整个弄没）：
     *   图标在的时候，框里要么像【满格参考】要么像【空参考】（两张参考里都有图标）；
     *   图标没了（开镜）→ 框里就是纯战场 → 和两张参考都不像。
     *   两张参考都还没有时无法判断 → 当作"在"（那种情况靠 23 秒兜底）。 */

    bool UltIconPresentNow()
    {double charge,presence;return ultHud!=null && ultBuf!=null && ultHud.Observe(ReadRgb(ultBuf),out charge,out presence);}


    static string Pct(double v) { return v < 0 ? "?" : (v * 100).ToString("0") + "%"; }

    /* ★ v6.7 判断"这一帧像不像真实游戏画面"。
     *   实测踩过的坑：走条测试窗口一关，抓到的是一块纯色桌面 → 被学成【空】参考（PNG 只有 327 字节），
     *   后面任何纯色画面都会被判成"没能量了"，音乐乱停。所以学参考前先看一眼亮度标准差。 */
    bool LooksLikeGameContent(Bitmap bmp, string what)
    {
        if (bmp == null) return false;
        try
        {
            byte[] px = ReadRgb(bmp);
            int n = bmp.Width * bmp.Height;
            if (px == null || n <= 0) return false;
            double sum = 0, sum2 = 0;
            for (int i = 0; i < n; i++)
            {
                double y = 0.299 * px[i * 3] + 0.587 * px[i * 3 + 1] + 0.114 * px[i * 3 + 2];
                sum += y; sum2 += y * y;
            }
            double mean = sum / n;
            double sd = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
            if (sd < 5.0)
            {
                Log("⚠ 不学习【" + what + "】参考：这一帧几乎是一块纯色（亮度标准差 " + sd.ToString("0.0") + "，正常游戏画面一般 >15）"
                    + " → 说明终极技能框那里现在没有游戏画面（游戏切后台了 / 测试窗口关掉了）。回到游戏里正常放一次技能就会自动学。");
                return false;
            }
            return true;
        }
        catch { return true; }
    }

    /* ★ v6.5 自动学习"满格"：你按 X 的那一刻画面就是满格状态，直接记下来（以后就不用标定了）
     *  ★ v6.7 返回"到底学没学到"，好让调用方决定要不要顺手开播。 */
    bool LearnFullFromCurrent()
    {
        try
        {
            if (ultBuf == null) return false;
            if (ultFullPx != null) return false;           // 已经有满格参考就不再自动改
            if (!LooksLikeGameContent(ultBuf, "满格")) return false;
            // ★ v6.6 保护：如果这一帧和"空参考"几乎一样，说明你按 X 时其实没满格 → 不学
            if (ultEmptyPx != null)
            {
                double r = UltChangedRatio(ultEmptyPx, ultBuf);
                if (r >= 0 && r < 0.03)
                {
                    Log("⚠ 不学习【满格】参考：这一帧和空图几乎一模一样（只有 " + (r * 100).ToString("0.0") + "% 的像素明显不同，看着是没能量的样子）—— 等能量满了再按 X 就会自动学");
                    return false;
                }
            }
            ultFullPx = ReadRgb(ultBuf);
            RebuildMaskFromLearn();
            SaveLearnShot(true);
            Log("✔ 自动学习【满格】：已把刚才的画面记成满格参考（你按 X 时是满格，所以这个就是满格的样子）→ 以后按 X 就会自动播了");
            ShowToast("✔ 已自动记住满格状态");
            FlushLog();
            return true;
        }
        catch (Exception ex) { Log("⚠ 自动学习满格失败: " + ex.Message); }
        return false;
    }

    /* ★ v6.8 自愈：每次你按 X（游戏只在满格时接受这个键）就把"满格参考"对齐到眼前这张真实画面。
     *   为什么必须有这一步：游戏里图标背后是活的战场，标定那张满格图和后来的画面差个几十个百分点很正常，
     *   如果满格参考不跟着更新，"待命"状态就永远点不亮（旧版本就是因此"局内没效果"）。
     *   保护：只在画面确实像游戏内容、且和旧参考差别明显（≥20%）时才换，避免无谓抖动。 */
    void RefreshFullRefOnPress()
    {
        try
        {
            if (ultBuf == null) return;
            if (!LooksLikeGameContent(ultBuf, "满格")) return;
            bool wasNew = (ultFullPx == null);
            if (!wasNew)
            {
                double r = UltChangedRatio(ultFullPx, ultBuf);
                if (r >= 0 && r < 0.20) return;             // 和旧参考够像，不用动
                Log("◇ 满格参考已按你这次按 X 时的真实画面更新（旧的那张和眼前差了 " + (r * 100).ToString("0") + "%，多半是标定时背景不同）");
            }
            else
                Log("✔ 自动学习【满格】：已把刚才的画面记成满格参考（你按 X 时是满格，所以这个就是满格的样子）→ 以后按 X 就会自动播了");
            ultFullPx = ReadRgb(ultBuf);
            RebuildMaskFromLearn();      // 会顺手把新的满格/空参考一起存盘
            ShowToast(wasNew ? "✔ 已自动记住满格状态" : "◇ 已把眼前这张画面记成满格");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 更新满格参考失败: " + ex.Message); }
    }

    /* ★ v6.5 自动学习"空"：技能放完、画面重新静止时记为空 */
    void LearnEmptyFromCurrent()
    {
        try
        {
            if (ultBuf == null) return;
            if (ultEmptyPx != null) return;
            if (!LooksLikeGameContent(ultBuf, "空")) return;
            // ★ v6.6 保护：如果这一帧和"满格参考"几乎一样，那它就是满格画面，绝不能拿去当"空"
            if (ultFullPx != null)
            {
                double r = UltChangedRatio(ultFullPx, ultBuf);
                if (r >= 0 && r < 0.03)
                {
                    Log("⚠ 不学习【空】参考：这一帧和满格图几乎一模一样（只有 " + (r * 100).ToString("0.0") + "% 的像素明显不同），学了会把满格当成空");
                    return;
                }
            }
            ultEmptyPx = ReadRgb(ultBuf);
            RebuildMaskFromLearn();     // ★ v6.7 以前这里漏了：不重建掩码、也不存盘 → 学到的空参考一重启就丢
            SaveLearnShot(false);
            Log("✔ 自动学习【空】：已把技能结束后的画面记成空参考（下次条变空就会自动停音乐）");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 自动学习空失败: " + ex.Message); }
    }

    /* 用自动学到的两张图重建"变化掩码"（只统计那圈条上的像素） */
    void RebuildMaskFromLearn()
    {
        try
        {
            if (ultFullPx == null) { ultMaskN = 0; return; }
            int n = ultW * ultH;
            if (ultMask == null || ultMask.Length != n) { ultMask = new bool[n]; ultDot = new double[n]; }
            if (ultEmptyPx == null)
            {
                // 只有满格图：先把整块都当掩码（够用，因为差异法是相对比较）
                for (int i = 0; i < n; i++) { ultMask[i] = true; ultDot[i] = 1; }
                ultMaskN = n; ultDotSum = n;
                SaveRefs();             // ★ v6.7 以前这里直接 return，满格参考永远不存盘 → 重启就白学
                return;
            }
            int cnt = 0; double sum = 0;
            for (int i = 0; i < n; i++)
            {
                int dr = ultFullPx[i * 3] - ultEmptyPx[i * 3];
                int dg = ultFullPx[i * 3 + 1] - ultEmptyPx[i * 3 + 1];
                int db = ultFullPx[i * 3 + 2] - ultEmptyPx[i * 3 + 2];
                if (Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db) > 60)
                { ultMask[i] = true; cnt++; ultDot[i] = dr * dr + dg * dg + db * db; sum += ultDot[i]; }
                else { ultMask[i] = false; ultDot[i] = 0; }
            }
            if (cnt < 30)   // 两张图差别太小 → 退回全掩码
            {
                for (int i = 0; i < n; i++) { ultMask[i] = true; ultDot[i] = 1; }
                ultMaskN = n; ultDotSum = n;
            }
            else { ultMaskN = cnt; ultDotSum = sum; }
            // 存盘（下次启动直接可用）
            SaveRefs();
        }
        catch (Exception ex) { Log("⚠ 重建掩码/存盘失败: " + ex.Message); }
    }

    /* ★ v6.7 把当前参考图存到 终极技能模板\技能NN\满格.png / 空.png（存了几张就存几张）。
     *   以前这里的 catch 是空的 —— 存盘失败你完全看不到，重启后又得重学一遍。 */

    void SaveRefs()
    {
        try
        {
            Directory.CreateDirectory(UltSkillDir(ultSkillIndex));
            List<string> saved = new List<string>();
            if (ultFullPx != null)
            {
                using (Bitmap bf = PxToBitmap(ultFullPx))
                { bf.Save(UltRefPath(ultSkillIndex, true), System.Drawing.Imaging.ImageFormat.Png); }
                saved.Add("满格");
            }
            if (ultEmptyPx != null)
            {
                using (Bitmap be = PxToBitmap(ultEmptyPx))
                { be.Save(UltRefPath(ultSkillIndex, false), System.Drawing.Imaging.ImageFormat.Png); }
                saved.Add("空");
            }
            if (saved.Count > 0)
                Log("（已存盘：" + string.Join("、", saved.ToArray()) + "参考 → 终极技能模板\\技能" + ultSkillIndex.ToString("00") + "\\满格.png / 空.png，下次开机直接可用）");
        }
        catch (Exception ex) { Log("⚠ 参考图存盘失败（不影响这次使用，但下次开机要重新学）: " + ex.Message); }
    }


    Bitmap PxToBitmap(byte[] px)
    {
        Bitmap b = new Bitmap(ultW, ultH, PixelFormat.Format24bppRgb);
        BitmapData bd = b.LockBits(new Rectangle(0, 0, ultW, ultH), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        unsafe
        {
            byte* p = (byte*)bd.Scan0;
            for (int y = 0; y < ultH; y++)
            {
                byte* row = p + (long)y * bd.Stride;
                for (int x = 0; x < ultW * 3; x++) row[x] = px[y * ultW * 3 + x];
            }
        }
        b.UnlockBits(bd);
        return b;
    }

    void SaveLearnShot(bool full)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            Bitmap b = PxToBitmap(full ? ultFullPx : ultEmptyPx);
            Bitmap big = new Bitmap(ultW * 3, ultH * 3, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(big))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(b, 0, 0, ultW * 3, ultH * 3);
            }
            string f = Path.Combine(outDir, "终极技能_自动学习_" + (full ? "满格" : "空") + "_" + DateTime.Now.ToString("HHmmss") + ".png");
            if (saveDebugImgs) big.Save(f, System.Drawing.Imaging.ImageFormat.Png);
            big.Dispose(); b.Dispose();
            if (saveDebugImgs) Log("📷 自动学习到的画面已存：" + f);
        }
        catch { }
    }

    /* 两个 byte[] 画面的平均差异（0~1），用于判断"画面有没有在动" */
    double UltDiffToBytes(byte[] a, Bitmap cur)
    {
        if (a == null || cur == null) return -1;
        byte[] now = ReadRgb(cur);
        if (now == null || now.Length != a.Length) return -1;
        long sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(now[i] - a[i]);
        return (double)sum / a.Length / 255.0;
    }

    /* ★ v6.7 "明显变了的像素占多少"（0~1）。比"整框平均差异"可靠得多：
     *   能量条那一圈只占框里一小部分，平均下来会把"整条走空"压成 10% 这种小数字，
     *   于是明明条已经空了、还被判成"满格"，音乐就停不下来。数"变了多少像素"不会被压扁。 */
    double UltChangedRatio(byte[] refPx, Bitmap cur)
    {
        if (refPx == null || cur == null) return -1;
        byte[] now = ReadRgb(cur);
        if (now == null || now.Length != refPx.Length) return -1;
        int n = refPx.Length / 3, cnt = 0;
        for (int i = 0; i < n; i++)
        {
            int d = Math.Abs(now[i * 3] - refPx[i * 3]) + Math.Abs(now[i * 3 + 1] - refPx[i * 3 + 1]) + Math.Abs(now[i * 3 + 2] - refPx[i * 3 + 2]);
            if (d > 60) cnt++;
        }
        return (double)cnt / Math.Max(1, n);
    }

    /* 台词一句就结束、背景音乐循环到技能结束；两路各用一个 WPF 播放器 →
     * 互相不干扰，也不会抢占击杀音效那条 winmm 通道 */
    /* ==================== ★ v6.8.5 播放器全部搬到界面线程（这是"暂停/音量不生效"的真凶）====================
     * 实测（内部测试工具\mptest.exe，用你自己的台词文件跑的）：
     *   MediaPlayer 在【抓屏检测线程】上创建之后，从【界面线程】调 Stop() / Close() / Volume= 一律抛
     *   InvalidOperationException：调用线程无法访问此对象，因为另一个线程拥有该对象。
     *   —— 而以前这些调用外面套着 catch{}，异常被吞掉、日志照样写"已停止"，声音其实一直在响。
     *   所以：① 两个播放器统一在【界面线程】创建；② 所有对播放器的操作一律回到界面线程执行；
     *        ③ 这些地方再也不再静默吞异常，失败会写进日志。 */

    void EnsureUltPlayers()
    {
        try
        {
            if (ultVoicePlayer == null) ultVoicePlayer = new System.Windows.Media.MediaPlayer();
            if (ultMusicPlayer == null)
            {
                ultMusicPlayer = new System.Windows.Media.MediaPlayer();
                ultMusicPlayer.MediaEnded += delegate
                {
                    try
                    {
                        if (UltAudioCurrent(ultAudioGeneration) && ultLoop[ultSkillIndex] == 1 && ultMusicPlayer != null)
                        { ultMusicPlayer.Position = TimeSpan.Zero; ultMusicPlayer.Play(); }
                    }
                    catch (Exception ex) { Log("⚠ 音乐循环重播失败: " + ex.Message); }
                };
            }
        }
        catch (Exception ex) { Log("⚠ 创建播放器失败: " + ex.Message); }
    }


    /* 把一段"操作播放器"的代码丢到界面线程去执行（界面线程就是创建播放器的线程，这样才不会抛跨线程异常） */
    void OnUi(Action act)
    {
        try
        {
            if (act == null) return;
            if (!IsHandleCreated) { act(); return; }
            if (InvokeRequired) BeginInvoke((MethodInvoker)delegate { try { act(); } catch (Exception ex) { Log("⚠ 播放器操作异常: " + ex.Message); } });
            else act();
        }
        catch (Exception ex) { Log("⚠ 播放器调度失败: " + ex.Message); }
    }

    /* ★ v6.8.5 "到底停没停"的硬证据：停止后 0.5 秒，在界面线程上读两次播放位置，
     *   位置还在往前走 = 没停住（会明确写 ✘）。以后不用再靠"日志写着已停止"来猜。 */

    void ScheduleUltStopCheck(string why)
    {
        int generation=System.Threading.Interlocked.CompareExchange(ref ultAudioGeneration,0,0);
        DelayOnUi(500,delegate
        {if(generation==ultAudioGeneration){Log("[停止检查] "+why+" 音乐="+PlayerStateNow(ultMusicPlayer));}});
    }


    string PlayerStateNow(System.Windows.Media.MediaPlayer mp)
    {
        if(mp==null)return "未创建";
        try{return mp.Source==null?"已关闭":"位置 "+mp.Position.TotalSeconds.ToString("F2")+" 秒";}catch{return "已关闭";}
    }


    /* 播放：★ 所有播放器操作都丢到界面线程执行（以前在检测线程直接建播放器 + 播放，
     *   导致暂停按钮/音量滑条所在的界面线程根本碰不了它） */

    void StartUltAudio(int k)
    {
        // ★ v7.1 多条台词：按模式（固定 / 随机 / 顺序）挑一条来播
        int generation=System.Threading.Interlocked.Increment(ref ultAudioGeneration);
        ultAudioSkill=k;ArmUltDeadline(generation);
        int vnum, vtotal;
        string vf = PickVoicePathValid(k, out vnum, out vtotal);
        string mf = ultMusic[k];
        int vv = ultVoiceVol[k], mv = ultMusicVol[k], lp = ultLoop[k];
        bool loop = (lp == 1);
        OnUi(delegate ()
        {
            if(!UltAudioCurrent(generation))return;
            EnsureUltPlayers();
            bool okV = false, okM = false;
            if (!string.IsNullOrEmpty(vf) && File.Exists(vf) && vv > 0)
            {
                try
                {
                    try { ultVoicePlayer.Stop(); } catch { }
                    try { ultVoicePlayer.Close(); } catch { }
                    ultVoicePlayer.Open(new Uri(vf));
                    ultVoicePlayer.Volume = Math.Max(0, Math.Min(1.0, vv / 100.0));
                    ultVoicePlayer.Play();
                    okV = true;
                }
                catch (Exception ex) { Log("⚠ 台词播放失败: " + ex.Message); }
            }
            if (!string.IsNullOrEmpty(mf) && File.Exists(mf) && mv > 0)
            {
                try
                {
                    try { ultMusicPlayer.Stop(); } catch { }
                    try { ultMusicPlayer.Close(); } catch { }
                    ultMusicPlayer.Open(new Uri(mf));
                    ultMusicPlayer.Volume = Math.Max(0, Math.Min(1.0, mv / 100.0));
                    ultMusicPlayer.Play();
                    okM = true;
                }
                catch (Exception ex) { Log("⚠ 背景音乐播放失败: " + ex.Message); }
            }
            Log("⚡ 终极技能 #" + k + (ultName[k].Length > 0 ? "（" + ultName[k] + "）" : "") + " 开始释放 → "
                + (okV ? ("播台词" + (vtotal > 1 ? ("[第" + vnum + "/" + vtotal + "条·" + VoiceModeName(k) + "]") : "") + "(音量" + vv + "%)")
                       : ("没台词" + (string.IsNullOrEmpty(vf) ? "（没设路径）" : (File.Exists(vf) ? "（音量为0）" : "（文件不存在）"))))
                + " + " + (okM ? ("播背景音乐" + (loop ? "(循环)" : "") + "(音量" + mv + "%)") : ("没音乐" + (string.IsNullOrEmpty(mf) ? "（没设路径）" : (File.Exists(mf) ? "（音量为0）" : "（文件不存在）"))))
                + "   （从你按下 X 到开始播：" + Math.Max(0,unchecked(Environment.TickCount-ultAcceptedKeyAt)) + "ms）");
            FlushLog();
            // ★ v7.0.1 开播不到 1 秒就检查一次"到底响了没"，没响自动重试（只在界面线程上做）
            ScheduleUltAudioStartCheck(vf, vv, mf, mv);
        });
        ultAudioCheckAt = 0;
    }



    /* ★ v7.0.1 首播自检 + 自动重试：
     *   程序刚启动后的第一次播放，WPF 播放器有时会"调了 Play 但位置一直是 0"（静音）。
     *   这里在开播 0.9 秒后各读两次播放位置：位置没往前走的那条，直接重新 Open+Play 一次。 */

    void ScheduleUltAudioStartCheck(string vf,int vv,string mf,int mv)
    {
        int generation=System.Threading.Interlocked.CompareExchange(ref ultAudioGeneration,0,0);
        DelayOnUi(900,delegate
        {
            if(!UltAudioCurrent(generation))return;
            double voice=ultVoicePlayer==null?-1:ultVoicePlayer.Position.TotalSeconds;
            double music=ultMusicPlayer==null?-1:ultMusicPlayer.Position.TotalSeconds;
            DelayOnUi(150,delegate
            {
                if(!UltAudioCurrent(generation))return;
                RetryUltTrack(generation,ultVoicePlayer,vf,vv,voice);
                RetryUltTrack(generation,ultMusicPlayer,mf,mv,music);
            });
        });
    }
    void RetryUltTrack(int generation,System.Windows.Media.MediaPlayer player,string file,int volume,double previous)
    {
        if(!UltAudioCurrent(generation) || player==null || previous<0 || previous>.08 || volume<=0 || !File.Exists(file))return;
        if(player.Source==null || player.Source!=new Uri(file) || player.Position.TotalSeconds>previous+.02)return;
        if(player.NaturalDuration.HasTimeSpan && player.NaturalDuration.TimeSpan.TotalSeconds<1.2)return;
        player.Stop();player.Close();player.Open(new Uri(file));player.Volume=Math.Max(0,Math.Min(1,volume/100.0));player.Play();
        Log("[v10.4] 仅对当前仍在释放且尚未起播的音轨重试");
    }

    static string RetryIfSilent(bool voice,string file,int vol,System.Windows.Media.MediaPlayer mp)
    {return "旧重试入口已禁用";}


    /* 只停背景音乐（技能正常结束时用；台词是"一句就结束"的，按原设计不硬切） */

    void StopUltAudio(string why){EndUltRun(why,true);}


    /* 两条全停（暂停、死亡、全部停止时用） */

    void StopUltAudioAll(string why,bool stopVoice)
    {
        int generation=System.Threading.Interlocked.Increment(ref ultAudioGeneration);CancelUltDeadline();ultAudioCheckAt=0;
        OnUi(delegate
        {
            if(generation!=ultAudioGeneration)return;
            try{if(ultMusicPlayer!=null){ultMusicPlayer.Stop();ultMusicPlayer.Close();}
                if(stopVoice && ultVoicePlayer!=null){ultVoicePlayer.Stop();ultVoicePlayer.Close();}}
            catch(Exception ex){Log("停止技能音频失败："+ex.Message);}
        });
        ScheduleUltStopCheck(why);
    }


    /* 手动试听：只放音频，不动检测状态 */
    void TestUltAudio(int which)   // 0=台词 1=背景音乐
    {
        int k = ultSkillIndex;
        string f;
        if (which == 0)
        {
            int n1, nt;
            f = PickVoicePathValid(k, out n1, out nt);      // ★ v7.1 多条台词时按当前模式挑一条
        }
        else f = ultMusic[k];
        int vol = (which == 0) ? ultVoiceVol[k] : ultMusicVol[k];
        TestPlayPath(f, vol, (which == 0 ? "台词" : "背景音乐"), k);
    }

    /* ★ v7.1 试听"列表里选中的那一条"（双击列表项也是这个） */
    void TestUltVoiceSelected()
    {
        int k = ultSkillIndex;
        string[] list = SplitVoiceList(ultVoice[k]);
        if (list.Length == 0) { Log("⚠ 终极技能 #" + k + " 的台词列表是空的，先点【➕ 添加多条台词…】"); FlushLog(); return; }
        int i = (lstUltVoice != null) ? lstUltVoice.SelectedIndex : -1;
        if (i < 0 || i >= list.Length) i = Math.Min(list.Length, Math.Max(1, ultVoicePick[k])) - 1;
        TestPlayPath(list[i], ultVoiceVol[k], "台词第" + (i + 1) + "条", k);
    }

    /* 播放指定路径（试听用；不影响自动播放状态） */

    void TestPlayPath(string f, int vol, string label, int k)
    {
        if (string.IsNullOrEmpty(f)) { Log("⚠ 终极技能 #" + k + " 还没设" + label + "文件"); FlushLog(); return; }
        if (!File.Exists(f)) { Log("⚠ 文件不存在: " + f); FlushLog(); return; }
        EndUltRun("手动试听",true);
        OnUi(delegate ()
        {
            try
            {
                EnsureUltPlayers();
                System.Windows.Media.MediaPlayer mp = (label == "背景音乐") ? ultMusicPlayer : ultVoicePlayer;
                try { mp.Stop(); } catch { }
                try { mp.Close(); } catch { }
                mp.Open(new Uri(f));
                mp.Volume = Math.Max(0, Math.Min(1.0, vol / 100.0));
                mp.Play();
                Log("♪ 试听终极技能 #" + k + " " + label + "：" + f + "  音量=" + vol + "%");
                FlushLog();
            }
            catch (Exception ex) { Log("⚠ 试听失败: " + ex.Message); FlushLog(); }
        });
    }


    /* ==================== ★ v7.1 多条台词的界面操作 ==================== */

    /* 按当前技能的数据重建台词列表 */
    void RefreshVoiceList()
    {
        try
        {
            if (lstUltVoice == null) return;
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            bool oldSync = ultDataSyncing;
            ultDataSyncing = true;
            int keep = lstUltVoice.SelectedIndex;
            lstUltVoice.Items.Clear();
            string[] list = SplitVoiceList(ultVoice[k]);
            int fx = Math.Max(1, ultVoicePick[k]);
            for (int i = 0; i < list.Length; i++)
            {
                bool isFixed = (ultVoiceMode[k] == 0 && (i + 1) == fx);
                lstUltVoice.Items.Add((i + 1) + (isFixed ? " ★ " : ". ") + Path.GetFileName(list[i])
                    + (File.Exists(list[i]) ? "" : "  ✘文件不存在"));
            }
            if (keep >= 0 && keep < lstUltVoice.Items.Count) lstUltVoice.SelectedIndex = keep;
            else if (lstUltVoice.Items.Count > 0) lstUltVoice.SelectedIndex = Math.Min(list.Length, fx) - 1;
            if (cmbUltVoiceMode != null) cmbUltVoiceMode.SelectedIndex = Math.Max(0, Math.Min(2, ultVoiceMode[k]));
            if (lblUltVoiceInfo != null)
            {
                if (list.Length == 0) lblUltVoiceInfo.Text = "列表空着 → 点【➕ 添加多条台词…】（可一次多选）";
                else if (list.Length == 1) lblUltVoiceInfo.Text = "只有 1 条台词（加了多条才能随机/顺序）";
                else lblUltVoiceInfo.Text = "共 " + list.Length + " 条 ｜ 当前：" + VoiceModeName(k) + " ｜ 第 " + fx + " 条带 ★";
            }
            ultDataSyncing = oldSync;
        }
        catch { ultDataSyncing = false; }
    }

    /* ➕ 添加多条台词（可一次多选） */
    void AddUltVoiceFiles()
    {
        try
        {
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择台词音频（按住 Ctrl / Shift 可以一次选多条）";
                d.Filter = "音频文件|*.wav;*.mp3;*.m4a;*.wma;*.aac;*.flac;*.ogg|所有文件|*.*";
                d.Multiselect = true;
                if (d.ShowDialog() != DialogResult.OK) return;
                List<string> all = new List<string>(SplitVoiceList(ultVoice[k]));
                int add = 0, skip = 0;
                for (int i = 0; i < d.FileNames.Length; i++)
                {
                    string p = d.FileNames[i];
                    if (all.Contains(p)) { skip++; continue; }
                    if (all.Count >= VOICE_MAX) { skip++; continue; }
                    all.Add(p); add++;
                }
                ultVoice[k] = string.Join("|", all.ToArray());
                if (ultVoiceMode[k] == 0 && ultVoicePick[k] > all.Count) ultVoicePick[k] = 1;
                WriteConfig(); RefreshVoiceList(); UpdateUltLabel();
                Log("♪ 终极技能 #" + k + " 台词列表已更新：新增 " + add + " 条" + (skip > 0 ? "（跳过 " + skip + " 条重复/超上限）" : "")
                    + "，现在共 " + all.Count + " 条，模式=" + VoiceModeName(k));
                FlushLog();
            }
        }
        catch (Exception ex) { Log("⚠ 添加台词失败: " + ex.Message); FlushLog(); }
    }

    /* 🗑 删除选中的那一条 */
    void RemoveSelectedVoice()
    {
        try
        {
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            List<string> all = new List<string>(SplitVoiceList(ultVoice[k]));
            int i = (lstUltVoice != null) ? lstUltVoice.SelectedIndex : -1;
            if (i < 0 || i >= all.Count) { Log("（先在上面的列表里选中一条再删）"); return; }
            string gone = Path.GetFileName(all[i]);
            all.RemoveAt(i);
            ultVoice[k] = string.Join("|", all.ToArray());
            if (ultVoiceMode[k] == 0 && ultVoicePick[k] > Math.Max(1, all.Count)) ultVoicePick[k] = 1;
            WriteConfig(); RefreshVoiceList(); UpdateUltLabel();
            Log("♪ 已从终极技能 #" + k + " 的台词列表里删除：" + gone + "（还剩 " + all.Count + " 条）");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 删除台词失败: " + ex.Message); }
    }

    /* 清空台词列表 */
    void ClearUltVoiceList()
    {
        try
        {
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            ultVoice[k] = "";
            ultVoicePick[k] = 1; ultVoiceNext[k] = 0;
            WriteConfig(); RefreshVoiceList(); UpdateUltLabel();
            Log("♪ 已清空终极技能 #" + k + " 的台词列表");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 清空台词失败: " + ex.Message); }
    }

    /* 📌 把列表里选中的那条设为"固定播放" */
    void SetFixedVoiceFromSelection()
    {
        try
        {
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            int n = SplitVoiceList(ultVoice[k]).Length;
            int i = (lstUltVoice != null) ? lstUltVoice.SelectedIndex : -1;
            if (n == 0) { Log("⚠ 台词列表是空的，先添加"); return; }
            if (i < 0 || i >= n) i = 0;
            ultVoiceMode[k] = 0; ultVoicePick[k] = i + 1;
            WriteConfig(); RefreshVoiceList(); UpdateUltLabel();
            Log("♪ 终极技能 #" + k + " 台词已设为【固定播放第 " + (i + 1) + " 条】" + (n > 1 ? "（想改成随机/顺序：用右边的【播放模式】下拉）" : ""));
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 设置固定台词失败: " + ex.Message); }
    }

    /* 界面上那一行状态（★ v6.8 写得明明白白：哪个技能、两张参考在不在、现在什么状态、框里有没有那圈红条） */

    string UltStateText()
    {
        if(gameMode!=0)return "终极技能仅在多人模式生效";
        if(ultSuspended)return "已暂停自动播放";
        if(ultFullPx==null)return "请在技能满格时按 Ctrl+Alt+F1 标定";
        return (ultRunning?"释放中":ultArmed?"满格待命":"等待满格")+" · 能量="+(ultCharge<0?"未知":(ultCharge*100).ToString("F0")+"%")+" · "+(ultEmptyPx==null?"满格能量环模式":"满/空参考模式");
    }


    /* ==================== ★ v6.0 终极技能：界面辅助 ==================== */
    ComboBox cmbUlt;
    TextBox txtUltName, txtUltVoice, txtUltMusic;
    CheckBox chkUltUse, chkUltLoop, chkUltBox, chkUltBeep;
    TrackBar sldUltVoice, sldUltMusic;
    Label lblVolUltVoice, lblVolUltMusic, lblUlt, lblUltList;
    // ★ v7.1 多条台词：列表 + 模式下拉 + 状态提示
    ListBox lstUltVoice; ComboBox cmbUltVoiceMode; Label lblUltVoiceInfo;
    Button btnUltResume;
    PictureBox picUlt; Bitmap ultPrevBmp; int ultPrevAt = 0;   // ★ v6.3 检测框画面预览
    NumericUpDown numUltX, numUltY, numUltW, numUltH, numUltSample, numUltConfirm, numUltFull, numUltEnd, numUltDrop, numUltMaxRun;

    /* 把当前技能的那套值同步到界面 */
    void UltApplyToUI()
    {
        try
        {
            int k = Math.Max(1, Math.Min(ULT_MAX, ultSkillIndex));
            ultSkillIndex = k;
            ultDataSyncing = true;
            if (cmbUlt != null && cmbUlt.SelectedIndex != k - 1) cmbUlt.SelectedIndex = k - 1;
            if (txtUltName != null) txtUltName.Text = ultName[k];
            if (txtUltMusic != null) txtUltMusic.Text = ultMusic[k];
            RefreshVoiceList();                      // ★ v7.1 多条台词列表（替代原来的单行文本框）
            if (chkUltUse != null) chkUltUse.Checked = ultUse[k] == 1;
            if (chkUltLoop != null) chkUltLoop.Checked = ultLoop[k] == 1;
            if (chkUltBeep != null) chkUltBeep.Checked = ultDebugBeep;
            if (sldUltVoice != null) sldUltVoice.Value = Math.Max(0, Math.Min(100, ultVoiceVol[k]));
            if (sldUltMusic != null) sldUltMusic.Value = Math.Max(0, Math.Min(100, ultMusicVol[k]));
            if (lblVolUltVoice != null) lblVolUltVoice.Text = ultVoiceVol[k] + "%";
            if (lblVolUltMusic != null) lblVolUltMusic.Text = ultMusicVol[k] + "%";
            ultDataSyncing = false;
            UpdateUltLabel();
        }
        catch { ultDataSyncing = false; }
    }
    volatile bool ultDataSyncing = false;

    /* 状态行 + 已配置概览 */
    void UpdateUltLabel()
    {
        try
        {
            if (lblUlt != null)
            {
                bool bad = ultMaskN < 30 || (ultVoice[ultSkillIndex].Length > 0 && !File.Exists(ultVoice[ultSkillIndex]))
                                     || (ultMusic[ultSkillIndex].Length > 0 && !File.Exists(ultMusic[ultSkillIndex]));
                lblUlt.ForeColor = bad ? Color.FromArgb(200, 40, 40) : Color.FromArgb(30, 100, 40);
                lblUlt.Text = "当前状态：" + UltStateText() + "    检测框=(" + ultX + "," + ultY + ") " + ultW + "x" + ultH
                    + "    " + UltFileState(ultSkillIndex);
            }
            if (lblUltList != null)
            {
                string s = "";
                int cnt = 0;
                for (int i = 1; i <= ULT_MAX; i++)
                    if (ultUse[i] == 1 && (!string.IsNullOrEmpty(ultVoice[i]) || !string.IsNullOrEmpty(ultMusic[i])))
                    { cnt++; if (s.Length < 900) s += (s.Length > 0 ? "、" : "") + i + (ultName[i].Length > 0 ? "(" + ultName[i] + ")" : ""); }
                lblUltList.Text = (cnt == 0
                    ? "还没有任何终极技能配了音频：在第 ② 组里选编号、填上这个技能的台词/音乐路径就行。"
                    : ("已配音频的终极技能（" + cnt + " 个）：" + s))
                    + "\r\n每个技能各存一套标定图（终极技能模板 文件夹）和两条音频，换技能不影响其它的。";
            }
        }
        catch { }
    }

    /* ★ v6.0 终极技能框：独立的一个小窗（和"图标区域框"同一套 IconBoxForm）
     *   只画终极技能那一个青色框 —— 不会再跟击杀栏框混在一起，也能跟其它框一起关掉 */
    IconBoxForm ultBox;

    void ShowUltBox()
    {
        if(calibrationEditing)return;

        try
        {
            if (gameMode != 0) { Log("⚠ 终极技能只在多人模式生效（现在翻到的是使命战场）"); FlushLog(); return; }
            if (ultBox == null || ultBox.IsDisposed) { ultBox = new IconBoxForm(false, true); ultBox.title = "终极技能框(充能条)"; }   // false,true = 青色
            ultBox.extra = ultCharge < 0 ? "图标隐藏或尚无有效读数" : ("充能 " + (ultCharge * 100).ToString("0") + "%");
            Rectangle live=CalUltRect();ultBox.SetRoi(live.X,live.Y,live.Width,live.Height);
            ultBox.Show(); ultBox.BringToFront(); ultBox.ForceRepaint();
            Log("已显示终极技能框: (" + ultX + "," + ultY + ") " + ultW + "x" + ultH
                + "   关闭方法：Ctrl+Alt+W ／ 界面上的勾 ／ 托盘右键→关闭检测框 ／ 主窗口按 Esc");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 显示终极技能框失败: " + ex.Message); }
    }

    void HideUltBox()
    {
        try { if (ultBox != null && !ultBox.IsDisposed) ultBox.Hide(); } catch { }
    }

    /* 刷新框里的充能读数（界面定时器里调） */
    void UpdateUltBoxReadout()
    {
        try
        {
            if (ultBox == null || ultBox.IsDisposed || !ultBox.Visible) return;
            ultBox.extra = ultCharge < 0
                ? "图标隐藏或尚无有效读数"
                : ("充能 " + (ultCharge * 100).ToString("0") + "%" + (ultRunning ? "  释放中" : ultArmed ? "  满格待放" : ""));
            Rectangle live=CalUltRect();ultBox.SetRoi(live.X,live.Y,live.Width,live.Height);
            ultBox.ForceRepaint();
        }
        catch { }
    }

    /* ★ v5.6 界面体检（只在带 --uidump 启动时写文件）：
     *   把每个控件的实际坐标列出来，并找出"谁的空白底盖住了谁"——Label 默认是不透明底，
     *   先加进去的控件在上面，所以一个很宽的 Label 会把后来加的按钮/勾选框压住。 */
    /* ★ v6.3 把"检测框此刻看到的画面"显示在界面上（每 0.5 秒刷一次，只在第②页才刷） */

    void UpdateUltPreview()
    {
        try
        {
            if(picUlt==null || picUlt.IsDisposed || curPage!=1 || unchecked(Environment.TickCount-ultPrevAt)<500)return;
            byte[] pixels=ultLatestPx;if(pixels==null)return;ultPrevAt=Environment.TickCount;
            Bitmap image=PxToBitmap(pixels);Bitmap old=ultPrevBmp;ultPrevBmp=image;picUlt.Image=image;if(old!=null)old.Dispose();
        }
        catch(Exception ex){Log("技能预览更新失败："+ex.Message);}
    }

    /* ★ v6.3 存一张"大范围截图"：以检测框为中心、向外扩一大圈（默认 800x600），
     *   这样你按一次 Ctrl+Alt+F5，我就能从图里看出"终极技能图标到底在框的哪个方位"，
     *   直接把正确的 框X/框Y 告诉你。 */
    void SaveUltWide()
    {
        try
        {
            Rectangle sc = Screen.PrimaryScreen.Bounds;
            int w = 800, h = 600;
            int x = Math.Max(0, Math.Min(sc.Width - w, ultX + ultW / 2 - w / 2));
            int y = Math.Max(0, Math.Min(sc.Height - h, ultY + ultH / 2 - h / 2));
            if (sc.Width < w) w = sc.Width;
            if (sc.Height < h) h = sc.Height;
            Directory.CreateDirectory(outDir);
            Bitmap b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                // 在图上把你当前检测框的位置画一个红框标出来，方便对齐看
                using (Pen p = new Pen(Color.Red, 3))
                    g.DrawRectangle(p, ultX - x, ultY - y, ultW, ultH);
            }
            string f = Path.Combine(outDir, "终极技能_大范围_" + DateTime.Now.ToString("HHmmss") + ".png");
            if (saveDebugImgs) b.Save(f, System.Drawing.Imaging.ImageFormat.Png);
            b.Dispose();
            if (saveDebugImgs)
            {
                Log("📷 已保存大范围截图（以检测框为中心 800x600，红框=你当前的检测框）：" + f);
                Log("   （这一张发我，我就能算出 框X/框Y 该改成多少；检测框当前=(" + ultX + "," + ultY + ") " + ultW + "x" + ultH + "）");
            }
            else Log("（调试图片输出已关闭：config.ini 里 保存调试图片=1 打开后再用这个按钮）");
            FlushLog();
            ShowToast("已保存大范围截图（见 输出 文件夹）");
        }
        catch (Exception ex) { Log("⚠ 保存大范围截图失败: " + ex.Message); }
    }

    /* ★ v6.3 逐个记录快捷键注册结果：这样日志里能直接看出哪个键被占用了 */
    void RegReport()
    {
        Log("快捷键注册：全部成功 ✔  （可用：Ctrl+Alt+Q/W/方向键、F1/F2/F3/F4 标定与暂停、Z/X/C 备选键；★ v7.6：Ctrl+Alt+S 拍一张带框的画面、Ctrl+Alt+I 切换微调目标为破甲图标框）");
    }
    void DumpUi(string file)
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("窗口 ClientSize = " + ClientSize.Width + "x" + ClientSize.Height
                + "   窗口状态=" + WindowState + "   窗口屏幕位置=" + Bounds
                + "   客户区原点屏幕坐标=" + PointToScreen(new Point(0, 0)));
            DumpContainer(pnlMP, "【多人页 pnlMP】", sb);
            DumpContainer(pnlUlt, "【终极技能页 pnlUlt】", sb);
            DumpContainer(pnlBR, "【战场页 pnlBR】", sb);
            if (grpBottom != null) DumpContainer(grpBottom, "【底部状态栏 grpBottom】", sb);
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    void DumpContainer(Control box, string title, StringBuilder sb)
    {
        if (box == null) return;
        sb.AppendLine();
        sb.AppendLine(title + "  bounds=" + box.Bounds
            + "  内容高=" + (box is ScrollableControl ? ((ScrollableControl)box).DisplayRectangle.Height.ToString() : "-")
            + "  可见高=" + box.ClientSize.Height);
        for (int i = 0; i < box.Controls.Count; i++)
        {
            Control g = box.Controls[i];
            sb.AppendLine(string.Format("  [{0,2}] {1,-12} {2,-26} {3} 可见={4}", i, g.GetType().Name, Cut(g.Text, 24), g.Bounds, g.Visible));
            if (g is GroupBox || g is Panel)
            {
                for (int j = 0; j < g.Controls.Count; j++)
                {
                    Control c = g.Controls[j];
                    sb.AppendLine(string.Format("        ({0,2}) {1,-12} {2,-30} {3} 可见={4}", j, c.GetType().Name, Cut(c.Text, 28), c.Bounds, c.Visible));
                }
                for (int a = 0; a < g.Controls.Count; a++)
                {
                    Control A = g.Controls[a];
                    for (int b = a + 1; b < g.Controls.Count; b++)
                    {
                        Control B = g.Controls[b];
                        if (!A.Bounds.IntersectsWith(B.Bounds)) continue;
                        if (A is Label && !(B is Label) && A.Text.Length > 0 && A.BackColor.A == 255)
                            sb.AppendLine("        ⚠ 遮挡: 靠前的 Label\"" + Cut(A.Text, 22) + "\" " + A.Bounds
                                + " 盖住了靠后的 " + B.GetType().Name + "\"" + Cut(B.Text, 22) + "\" " + B.Bounds);
                        else if (!(A is Label && B is Label))
                            sb.AppendLine("        · 重叠: " + A.GetType().Name + "\"" + Cut(A.Text, 14) + "\" 与 "
                                + B.GetType().Name + "\"" + Cut(B.Text, 14) + "\"");
                    }
                }
            }
        }
    }

    static string Cut(string s, int n)
    {
        if (s == null) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= n ? s : s.Substring(0, n) + "…";
    }

    /* ★ v5.6 界面自检：窗口真正显示出来之后再量一次（构造函数里量到的是显示前的旧尺寸） */
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            Log("界面自检: 多人页 内容高=" + pnlMP.DisplayRectangle.Height + "px 可见高=" + pnlMP.ClientSize.Height + "px"
                + "   战场页 内容高=" + pnlBR.DisplayRectangle.Height + "px 可见高=" + pnlBR.ClientSize.Height + "px"
                + "   窗口=" + ClientSize.Width + "x" + ClientSize.Height
                + (pnlMP.DisplayRectangle.Height > pnlMP.ClientSize.Height ? "（多人页要往下滚一点才能看到最后一组）" : "（多人页一屏放得下）"));
            FlushLog();
            // ★ v6.0：测试/自动标定用 —— 启动时带上 --ultcalfull / --ultcalempty，2.5 秒后自动标定一次
            if (startupArgs != null && (startupArgs.IndexOf("--ultcalfull") >= 0 || startupArgs.IndexOf("--ultcalempty") >= 0))
            {
                bool wantFull = startupArgs.IndexOf("--ultcalfull") >= 0;
                Timer ut = new Timer();
                ut.Interval = 2500;
                ut.Tick += delegate
                {
                    ut.Stop();
                    Log("（测试模式：自动标定终极技能 " + (wantFull ? "满格" : "空") + "）");
                    UltCalibrate(wantFull, false);
                };
                ut.Start();
            }
            // ★ v6.0：带上 --ultbox 启动就直接把终极技能框显示出来（调框用）
            if (startupArgs != null && startupArgs.IndexOf("--ultbox") >= 0)
            {
                Timer bt = new Timer();
                bt.Interval = 1500;
                bt.Tick += delegate { bt.Stop(); chkUltBox.Checked = true; ShowUltBox(); };
                bt.Start();
            }
            // 测试用：--burst 启动 3 秒后自动开始连拍（我来验证这个功能用的是否正常）
            if (startupArgs != null && startupArgs.IndexOf("--burst") >= 0)
            {
                Timer bt2 = new Timer();
                bt2.Interval = 3000;
                bt2.Tick += delegate { bt2.Stop(); StartUltBurst(); };
                bt2.Start();
            }
            if (startupArgs != null && startupArgs.IndexOf("--uidump") >= 0)
            {
                string f = Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "界面体检.txt");
                DumpUi(f);
                Log("界面体检已写入: " + f);
                FlushLog();
            }
            // 测试用：--calibshot 启动 3 秒后自动拍一张带框的校准截图（我来验证这个功能是否正常）
            if (startupArgs != null && startupArgs.IndexOf("--autoalign") >= 0)
            {
                Timer at = new Timer();
                at.Interval = 3000;
                at.Tick += delegate { at.Stop(); AutoAlignFeedBox("自动测试"); };
                at.Start();
            }
            if (startupArgs != null && startupArgs.IndexOf("--calibshot") >= 0)
            {
                Timer ct = new Timer();
                ct.Interval = 3000;
                ct.Tick += delegate { ct.Stop(); SaveCalibShot("自动测试"); };
                ct.Start();
            }
        }
        catch { }
    }

    /* ★ v6.8.2 Raw Input 的键盘消息统一在上面那个 WndProc 里接（这个类本来就有一个 WndProc 重写） */

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // ★ v6.8.2 按键监听：窗口句柄一建好就注册 Raw Input（全屏游戏里也能收到键盘），
        //   键盘钩子也装在界面线程上（以前装后台线程没消息循环 → 一个事件都收不到）
        if (ultUseKeyTrigger) { try { RegisterRawKeyboard(Handle); } catch { } try { InstallKeyboardHookOnUiThread(); } catch { } }
        // ★ v7.0.1 注意：这里【不再】提前创建两个播放器了。
        //   实测（22:32 第一次按 X 两条都停在 0.0 秒静音，22:35 第二次就正常 0.9 秒）：
        //   程序一启动就建好、然后放着很久不用，第一次 Open+Play 会没声音；
        //   而"用到时才建"（三杀 BGM 一直这么做）从来没出过这个问题。
        //   所以改成：第一次播放时在界面线程现建现用 + 开播后自动检查、没响就重试一次。
        hotkeyFail = "";
        Reg(1, MOD_CONTROL | MOD_ALT, Keys.Q, "Ctrl+Alt+Q(开始/停止)");
        Reg(2, MOD_CONTROL | MOD_ALT, Keys.W, "Ctrl+Alt+W(显隐检测框)");
        Reg(3, MOD_CONTROL | MOD_ALT, Keys.Up, "Ctrl+Alt+↑(上移)");
        Reg(4, MOD_CONTROL | MOD_ALT, Keys.Down, "Ctrl+Alt+↓(下移)");
        Reg(5, MOD_CONTROL | MOD_ALT, Keys.Left, "Ctrl+Alt+←(左移)");
        Reg(6, MOD_CONTROL | MOD_ALT, Keys.Right, "Ctrl+Alt+→(右移)");
        Reg(7, MOD_CONTROL | MOD_ALT | MOD_SHIFT, Keys.Up, "Ctrl+Alt+Shift+↑(行高+)");
        Reg(8, MOD_CONTROL | MOD_ALT | MOD_SHIFT, Keys.Down, "Ctrl+Alt+Shift+↓(行高-)");
        Reg(9, MOD_CONTROL | MOD_ALT, Keys.OemCloseBrackets, "Ctrl+Alt+](行距+)");
        Reg(10, MOD_CONTROL | MOD_ALT, Keys.OemOpenBrackets, "Ctrl+Alt+[(行距-)");
        Reg(11, MOD_CONTROL | MOD_ALT, Keys.D9, "Ctrl+Alt+9(暂停/继续图标2音乐)");
        Reg(12, MOD_CONTROL | MOD_ALT, Keys.D0, "Ctrl+Alt+0(暂停/继续图标2音乐·备用键)");
        Reg(13, MOD_CONTROL | MOD_ALT, Keys.B, "Ctrl+Alt+B(暂停/继续三杀BGM)");
        Reg(14, MOD_CONTROL | MOD_ALT, Keys.F1, "Ctrl+Alt+F1(标定终极技能·满格)");
        Reg(15, MOD_CONTROL | MOD_ALT, Keys.F2, "Ctrl+Alt+F2(标定终极技能·空)");
        Reg(16, MOD_CONTROL | MOD_ALT, Keys.F3, "Ctrl+Alt+F3(暂停/恢复终极技能自动播放)");
        Reg(17, MOD_CONTROL | MOD_ALT, Keys.F4, "Ctrl+Alt+F4(存一张终极技能检测框截图)");
        // ★ v6.3 字母键备选（F 键常被游戏/键盘的 Fn 功能抢走，字母键更保险）
        Reg(18, MOD_CONTROL | MOD_SHIFT, Keys.D1, "Ctrl+Shift+1(标定终极技能·满格)");
        Reg(19, MOD_CONTROL | MOD_SHIFT, Keys.D2, "Ctrl+Shift+2(标定终极技能·空)");
        Reg(20, MOD_CONTROL | MOD_SHIFT, Keys.D3, "Ctrl+Shift+3(暂停/恢复终极技能)");
        Reg(21, MOD_CONTROL | MOD_SHIFT, Keys.D4, "Ctrl+Shift+4(存大范围截图·定位框用)");
        Reg(22, MOD_CONTROL | MOD_ALT, Keys.S, "Ctrl+Alt+S(拍一张带框的校准截图·独占全屏也能用)");
        Reg(23, MOD_CONTROL | MOD_ALT, Keys.I, "Ctrl+Alt+I(切换微调目标：破甲图标框 ⇄ 击杀栏框)");
        // ★ v7.6 备用微调键：小键盘（Ctrl+Alt+数字键盘）—— 万一显卡驱动/游戏把 Ctrl+Alt+方向键 吃掉了，用这组
        Reg(24, MOD_CONTROL | MOD_ALT, Keys.NumPad8, "Ctrl+Alt+小键盘8(上移)");
        Reg(25, MOD_CONTROL | MOD_ALT, Keys.NumPad2, "Ctrl+Alt+小键盘2(下移)");
        Reg(26, MOD_CONTROL | MOD_ALT, Keys.NumPad4, "Ctrl+Alt+小键盘4(左移)");
        Reg(27, MOD_CONTROL | MOD_ALT, Keys.NumPad6, "Ctrl+Alt+小键盘6(右移)");
        Reg(28, MOD_CONTROL | MOD_ALT, Keys.NumPad9, "Ctrl+Alt+小键盘9(加高)");
        Reg(29, MOD_CONTROL | MOD_ALT, Keys.NumPad3, "Ctrl+Alt+小键盘3(减高)");
        Reg(30, MOD_CONTROL | MOD_ALT, Keys.NumPad7, "Ctrl+Alt+小键盘7(减宽)");
        Reg(31, MOD_CONTROL | MOD_ALT, Keys.NumPad1, "Ctrl+Alt+小键盘1(加宽)");
        Reg(32, MOD_CONTROL | MOD_ALT, Keys.A, "Ctrl+Alt+A(自动对齐击杀栏框：扫全屏找名字行)");
        Reg(33, MOD_CONTROL | MOD_ALT, Keys.R, "Ctrl+Alt+R(重置多人进阶音效计数)");
        
if (hotkeyFail.Length > 0)
        {
            
Log("⚠ 以下快捷键被其他程序占用，没能注册成功: " + hotkeyFail);
            
Log("   （显卡驱动常占用 Ctrl+Alt+方向键。检测框仍可用界面按钮/托盘菜单/Ctrl+Alt+W 关闭）");
            FlushLog();
        
}
        
else { Log("快捷键注册成功（Ctrl+Alt+Q/W/方向键）"); RegReport(); }
    
}
    
bool Reg(int id, uint mod, Keys k, string name)
    {
        
bool ok = false;
        
try { ok = RegisterHotKey(Handle, id, mod, (uint)k); 
} 
catch { 
}
        
if (!ok) hotkeyFail += name + "  ";
        
return ok;
    
}
    
protected override void OnHandleDestroyed(EventArgs e)
    {
        
        for (int i = 1; i <= 33; i++) UnregisterHotKey(Handle, i);
        base.OnHandleDestroyed(e);
    
}
    
protected override void WndProc(ref Message m)
    {
        // ★ v6.8.2 接住 Raw Input 的键盘消息（WM_INPUT）：这是"游戏在前台也能听到按键"的独立通道，
        //   万一反外挂把键盘钩子拦了，这条还能用
        if (m.Msg == WM_INPUT) { try { HandleRawInputMessage(m.LParam); } catch { } }
        if (m.Msg == WM_SHOWME) { ShowMain(); return; 
}   // 有人重复启动了程序 → 把本窗口弹出来
        if (m.Msg == WM_HOTKEY)
        {
            
int id = m.WParam.ToInt32();
            
if (id == 1) { DoHotkeyAction("toggle", "系统热键"); return; 
}
            
if (id == 2) { DoHotkeyAction("box", "系统热键"); return; 
}
            
if (id == 3) { DoHotkeyAction("nudge_up", "系统热键"); return; 
}
            
if (id == 4) { DoHotkeyAction("nudge_down", "系统热键"); return; 
}
            
if (id == 5) { DoHotkeyAction("nudge_left", "系统热键"); return; 
}
            
if (id == 6) { DoHotkeyAction("nudge_right", "系统热键"); return; 
}
            
if (id == 7) { DoHotkeyAction("nudge_h+", "系统热键"); return; 
}
            
if (id == 8) { DoHotkeyAction("nudge_h-", "系统热键"); return; 
}
            
if (id == 9) { DoHotkeyAction("nudge_w+", "系统热键"); return; 
}
            
if (id == 10) { DoHotkeyAction("nudge_w-", "系统热键"); return; 
}
            if (id == 11) { ToggleIcon2Music(); return; }
            if (id == 12) { ToggleIcon2Music(); return; }
            if (id == 13) { ToggleBgm(); return; }
            if (id == 14) { DoHotkeyAction("calibfull", "系统热键"); return; }
            if (id == 15) { DoHotkeyAction("calibempty", "系统热键"); return; }
            if (id == 16) { DoHotkeyAction("pause", "系统热键"); return; }
            if (id == 17) { DoHotkeyAction("shot", "系统热键"); return; }
            if (id == 18) { DoHotkeyAction("calibfull", "系统热键"); return; }
            if (id == 19) { DoHotkeyAction("calibempty", "系统热键"); return; }
            if (id == 20) { DoHotkeyAction("pause", "系统热键"); return; }
            if (id == 21) { SaveUltWide(); return; }
            if (id == 22) { DoHotkeyAction("calibshot", "系统热键"); return; }
            if (id == 23) { DoHotkeyAction("nudgetarget", "系统热键"); return; }
            if (id == 24) { DoHotkeyAction("nudge_up", "系统热键·小键盘"); return; }
            if (id == 25) { DoHotkeyAction("nudge_down", "系统热键·小键盘"); return; }
            if (id == 26) { DoHotkeyAction("nudge_left", "系统热键·小键盘"); return; }
            if (id == 27) { DoHotkeyAction("nudge_right", "系统热键·小键盘"); return; }
            if (id == 28) { DoHotkeyAction("nudge_h+", "系统热键·小键盘"); return; }
            if (id == 29) { DoHotkeyAction("nudge_h-", "系统热键·小键盘"); return; }
            if (id == 30) { DoHotkeyAction("nudge_w-", "系统热键·小键盘"); return; }
            if (id == 31) { DoHotkeyAction("nudge_w+", "系统热键·小键盘"); return; }
            if (id == 32) { DoHotkeyAction("autoalign", "系统热键"); return; }
            if (id == 33) { DoHotkeyAction("progressreset", "系统热键"); return; }
        
}
        base.WndProc(ref m);
    
}
    /* ★ v7.6 切换"方向键微调谁"：击杀栏框 ⇄ 破甲图标框（Ctrl+Alt+I，或点战场页④的勾选框） */
    /* ★ v7.9c 刷新"方向键现在调哪个框"的提示 */
    /* ★ v7.9d 报告屏幕上那个检测框窗口的真实位置（用来证明"框确实跟着走了"） */

string BoxPosText(){return calBoxesShown?" ｜ 显示框与实际扫描区域一致":" ｜ 检测框已隐藏";}


    void UpdateNudgeTargetLabel()
    {
        try
        {
            if (lblNudgeNow == null) return;
            lblNudgeNow.Text = nudgeIconBox ? "→ 方向键现在调：【破甲图标框】" : "→ 方向键现在调：【击杀栏框】";
        }
        catch { }
    }

    bool nudgeUiSync = false;
    void ToggleNudgeTarget()
    {
        nudgeIconBox = !nudgeIconBox;
        try
        {
            nudgeUiSync = true;
            if (chkIconNudge != null && chkIconNudge.Checked != nudgeIconBox) chkIconNudge.Checked = nudgeIconBox;
        }
        catch { }
        finally { nudgeUiSync = false; }
        WriteConfig();
        Log(nudgeIconBox
            ? "🎯 微调目标 → 破甲图标框（当前 (" + iconRoiX + "," + iconRoiY + ") " + iconRoiW + "x" + iconRoiH + "）：Ctrl+Alt+↑↓←→ 移动、Ctrl+Alt+Shift+↑↓ 改高、Ctrl+Alt+[ ] 改宽；改完按 Ctrl+Alt+S 拍一张核对"
            : "🎯 微调目标 → 击杀栏框（多人3行 / 战场2行）");
        FlushLog();
        UpdateNudgeTargetLabel();
        ShowToast(nudgeIconBox ? "🎯 现在调：破甲图标框" : "🎯 现在调：击杀栏框");
    }

    /* 校准微调：dRowY=三行整体上下移，dX=左右移，dH=行高变化，dPitch=行距变化 */
    int lastNudge = 0, lastNudgeLog = 0;
    void NudgeCalib(int dRowY, int dX, int dH, int dPitch, string from = "")
    {
        if(calibrationEditing)return;
        if(CalHasFeed(gameMode) || CalHas(gameMode,"armor")){Log("此模式已使用可视化校准，请在拖动校准窗口调整，或恢复此框原配置后再使用旧微调。");return;}

        int nn = Environment.TickCount;
        if (nn - lastNudge < 120)
        {
            // ★ v7.6 按键收到了但因为"太快"被挡下也要留痕，否则你只会觉得"按键没反应"
            if (nn - lastNudgeLog >= 1000)
            {
                lastNudgeLog = nn;
                Log("🎯 微调键收到了（来源：" + from + "），但距上一次只过了 " + (nn - lastNudge) + "ms → 这次没推（防连发 120ms）");
            }
            return;
        }
        lastNudge = nn;
        lastCalibTouch = Environment.TickCount;
        /* ★ v7.6 微调目标 = 破甲图标框（你要的"用按键直接调破甲框的位置"）：
           Ctrl+Alt+I 可以切换微调目标（击杀栏框 ⇄ 破甲图标框），也可以勾战场页④里那个勾选框。
           方向键的规则和调击杀栏框时完全一样：↑↓ 上下、←→ 左右、Ctrl+Alt+Shift+↑↓ 改高、[ ] 改宽。 */
        if (nudgeIconBox)
        {
            try
            {
                iconRoiX += dX; iconRoiY += dRowY;
                iconRoiH = Math.Max(60, Math.Min(1200, iconRoiH + dH));
                iconRoiW = Math.Max(60, Math.Min(1200, iconRoiW + dPitch));
                if (iconRoiX < 0) iconRoiX = 0;
                if (iconRoiY < 0) iconRoiY = 0;
                iconSpot = Rectangle.Empty;          // 旧位置作废，免得快扫还盯着老地方
                lastIconSeenFast = 0; lastIconSeenFull = 0;
                if (numIconX != null) { numIconX.Value = Clamp(numIconX, iconRoiX); numIconY.Value = Clamp(numIconY, iconRoiY); }
                if (numIconW != null) { numIconW.Value = Clamp(numIconW, iconRoiW); numIconH.Value = Clamp(numIconH, iconRoiH); }
                WriteConfig();
                UpdateBoxOverlay();
                Log("🎯 破甲图标框 → (" + iconRoiX + "," + iconRoiY + ") " + iconRoiW + "x" + iconRoiH
                    + "（来源：" + from + "；按 Ctrl+Alt+S 拍一张就能看出对准了没）");
                FlushLog();
            }
            catch { }
            return;
        }
        try
        {
            
for (int i = 0; i < 3; i++) slotY[i] += dRowY;
            slotY[1] += dPitch; slotY[2] += dPitch * 2;
            FEED_X += dX;
            ROW_H = Math.Max(10, Math.Min(120, ROW_H + dH));
            
if (FEED_X < 0) FEED_X = 0;
            
for (int i = 0; i < 3; i++) if (slotY[i] < 0) slotY[i] = 0;
            SaveActiveToMode();
            SyncCalibToUI();
            WriteConfig();
            UpdateBoxOverlay();
            // ★ v7.6 每次微调都留一行日志（含"哪条通道收到的"）—— 这样"按键到底有没有到程序"一看就知道
            Log("🎯 击杀栏框 → 行1Y=" + slotY[0] + " 行2Y=" + slotY[1] + " 行3Y=" + slotY[2] + " 左区X=" + FEED_X
                + " 宽=" + FEED_W + " 行高=" + ROW_H + "（来源：" + from + "）" + BoxPosText());
            FlushLog();      // ★ v7.9c 立刻落盘：按了方向键有没有生效，看日志就知道
            FlushLog();      // ★ v7.9c 立刻落盘：这样"按了方向键有没有生效"看日志就知道
        
}
        
catch { 
}
    
}
    
    void SyncCalibToUI()
    {
        calibLock = true;
        try
        {
            // 第一页 = 多人那套框
            if (numFeedX != null) { numFeedX.Value = Clamp(numFeedX, mpFeedX); numFeedW.Value = Clamp(numFeedW, mpFeedW); }
            if (numRowY != null) for (int i = 0; i < 3; i++) if (numRowY[i] != null) numRowY[i].Value = Clamp(numRowY[i], mpSlotY[i]);
            if (numRowH != null) numRowH.Value = Clamp(numRowH, mpRowH);
            // 第二页 = 战场那套框
            if (numBrFeedX != null) { numBrFeedX.Value = Clamp(numBrFeedX, brFeedX); numBrFeedW.Value = Clamp(numBrFeedW, brFeedW); }
        /* ★ v6.0 终极技能的框和判定参数同步进数字框（用 Clamp 防止越界） */
        if (numUltX != null)
        {
            ultDataSyncing = true;
            try
            {
                numUltX.Value = Math.Max(numUltX.Minimum, Math.Min(numUltX.Maximum, ultX));
                numUltY.Value = Math.Max(numUltY.Minimum, Math.Min(numUltY.Maximum, ultY));
                numUltW.Value = Math.Max(numUltW.Minimum, Math.Min(numUltW.Maximum, ultW));
                numUltH.Value = Math.Max(numUltH.Minimum, Math.Min(numUltH.Maximum, ultH));
                numUltSample.Value = Math.Max(numUltSample.Minimum, Math.Min(numUltSample.Maximum, ultSampleMs));
                numUltConfirm.Value = Math.Max(numUltConfirm.Minimum, Math.Min(numUltConfirm.Maximum, ultConfirm));
                numUltFull.Value = Math.Max(numUltFull.Minimum, Math.Min(numUltFull.Maximum, (int)Math.Round(ultFullThr * 100)));
                numUltEnd.Value = Math.Max(numUltEnd.Minimum, Math.Min(numUltEnd.Maximum, (int)Math.Round(ultEndThr * 100)));
                numUltDrop.Value = Math.Max(numUltDrop.Minimum, Math.Min(numUltDrop.Maximum, (int)Math.Round(ultDropThr * 100)));
                numUltMaxRun.Value = Math.Max(numUltMaxRun.Minimum, Math.Min(numUltMaxRun.Maximum, ultMaxRunMs / 1000));
            }
            catch { }
            ultDataSyncing = false;
        }
            if (numBrRowY != null) for (int i = 0; i < 2; i++) if (numBrRowY[i] != null) numBrRowY[i].Value = Clamp(numBrRowY[i], brSlotY[i]);
            if (numBrRowH != null) numBrRowH.Value = Clamp(numBrRowH, brRowH);
            // 图标区域（共用，战场）
            if (numIconX != null)
            {
                numIconX.Value = Clamp(numIconX, iconRoiX); numIconY.Value = Clamp(numIconY, iconRoiY);
                numIconW.Value = Clamp(numIconW, iconRoiW); numIconH.Value = Clamp(numIconH, iconRoiH);
            }
        }
        catch { }
        calibLock = false; calibSyncedOnce = true;
    }
    
static decimal Clamp(NumericUpDown n, int v)
    {
        
if (v < n.Minimum) v = (int)n.Minimum;
        
if (v > n.Maximum) v = (int)n.Maximum;
        
return v;
    
}
    
    void ApplyCalibFromUI()
    {
        if(calibrationEditing)return;

        if (calibLock) return;
        if (uiBuilding || !calibReady) return;
        if (!calibSyncedOnce) return;          // ★ 首次把配置同步到界面之前，绝不回写（防框被清零）
        lastCalibTouch = Environment.TickCount;
        // 【诊断】把"界面→存档"的每次回写记进日志（排查框值被清零这类问题）
        try
        {
            int nf = (int)numFeedX.Value, nw = (int)numFeedW.Value, nh = (int)numRowH.Value;
            int bf = (numBrFeedX == null) ? -1 : (int)numBrFeedX.Value;
            if (nf != mpFeedX || nw != mpFeedW || nh != mpRowH || (int)numRowY[0].Value != mpSlotY[0] || bf != brFeedX)
                Log("[校准回写] 界面值: 多人 " + nf + "/" + nw + "/" + (int)numRowY[0].Value + "/" + (int)numRowY[1].Value + "/" + (int)numRowY[2].Value + "/" + nh
                    + "  战场 " + bf + "/" + ((numBrFeedW == null) ? -1 : (int)numBrFeedW.Value)
                    + "  ｜ 存档原值: 多人 " + mpFeedX + "/" + mpFeedW + "/" + mpSlotY[0] + "  战场 " + brFeedX + "/" + brFeedW);
        }
        catch { }
        try
        {
            // 第一页 = 多人那套框：写进多人存档；如果当前就是多人模式，同时更新生效值
            if (numFeedX != null)
            {
                mpFeedX = (int)numFeedX.Value; mpFeedW = (int)numFeedW.Value;
                for (int i = 0; i < 3; i++) mpSlotY[i] = (int)numRowY[i].Value;
                mpRowH = (int)numRowH.Value;
                if (gameMode == 0) { FEED_X = mpFeedX; FEED_W = mpFeedW; ROW_H = mpRowH; for (int i = 0; i < 3; i++) slotY[i] = mpSlotY[i]; }
            }
            // 第二页 = 战场那套框
            if (numBrFeedX != null)
            {
                brFeedX = (int)numBrFeedX.Value; brFeedW = (int)numBrFeedW.Value;
                for (int i = 0; i < 2; i++) brSlotY[i] = (int)numBrRowY[i].Value;
                brRowH = (int)numBrRowH.Value;
                if (gameMode == 1) { FEED_X = brFeedX; FEED_W = brFeedW; ROW_H = brRowH; for (int i = 0; i < 3; i++) slotY[i] = brSlotY[i]; }
            }
            if (numIconX != null)
            {
                iconRoiX = (int)numIconX.Value; iconRoiY = (int)numIconY.Value;
                iconRoiW = (int)numIconW.Value; iconRoiH = (int)numIconH.Value;
                if (iconBox != null && !iconBox.IsDisposed) { iconBox.SetRoi(iconRoiX, iconRoiY, iconRoiW, iconRoiH); iconBox.ForceRepaint(); }
                if (icon2Enabled)
                {
                    if (icon2Box == null || icon2Box.IsDisposed) icon2Box = new IconBoxForm(true);
                    Rectangle countdownBox=CalIcon2Rect();
                    icon2Box.SetRoi(countdownBox.X,countdownBox.Y,countdownBox.Width,countdownBox.Height);
                    icon2Box.Show(); icon2Box.BringToFront(); icon2Box.ForceRepaint();
                }
            }
            WriteConfig();
            UpdateBoxOverlay();
            // ★ v6.0：终极技能那一页的框/参数（也是在同一个回写里处理）
            try
            {
                if (numUltX != null && !ultDataSyncing)
                {
                    ultX = (int)numUltX.Value; ultY = (int)numUltY.Value;
                    ultW = Math.Max(20, (int)numUltW.Value); ultH = Math.Max(20, (int)numUltH.Value);
                    ultSampleMs = (int)numUltSample.Value;
                    ultConfirm = (int)numUltConfirm.Value;
                    ultFullThr = (int)numUltFull.Value / 100.0;
                    ultEndThr = (int)numUltEnd.Value / 100.0;
                    ultDropThr = (int)numUltDrop.Value / 100.0;
                    ultMaxRunMs = (int)numUltMaxRun.Value * 1000;
                    UpdateUltBoxReadout();
                    UpdateUltLabel();
                }
            }
            catch { }
        }
        catch { }
    }
    
public void EnableBoxOnStart()
    {
        
bool now = (calBoxesShown);
        
if (!now) SetBox(true);
        
SyncBoxChecks();
    
}
    /* Esc 属于"对话框按键"，不会走 KeyDown，必须在这里拦 */
    protected override bool ProcessDialogKey(Keys keyData)
    {
        
if ((keyData & Keys.KeyCode) == Keys.Escape)
        {
            SetBox(false);
            
SyncBoxChecks();
            
Log("按 Esc 关闭检测框");
            FlushLog();
            
return true;
        
}
        
return base.ProcessDialogKey(keyData);
    
}
    
void KeepOnTop(Form f)
    {
        try { if (f != null && !f.IsDisposed && f.Visible) SetWindowPos(f.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); } catch { }
    }

void SetBox(bool show){CalSetBoxes(show);}

void UpdateBoxOverlay(){CalUpdateBoxes();}

    /* ==================== ★ v7.5 校准截图（独占全屏专用：拍一张"带框的画面"给你看）====================
       为什么需要它：独占全屏时 Windows 的桌面合成被游戏接管，任何外部程序的窗口（我们的检测框、
       别的软件的血条/帧数）都画不到游戏画面上 —— 这是机制，不是开关被删。所以游戏里看不到框。
       这个功能：按 Ctrl+Alt+S（或点界面按钮 / 托盘菜单）→ 抓一张当前画面 → 把此刻所有的框
       按屏幕上的同样颜色画在这张图上 → 存到 输出\校准截图_*.png 并弹出来给你看。
       用的就是"当前模式已生效的那套框"（LoadModeBox 装好的值），所以多人/战场都对。 */
    bool ForegroundLooksFullscreen()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            if (h == Handle) return false;
            RECT r;
            if (!GetWindowRect(h, out r)) return false;
            Rectangle b = Screen.FromHandle(h).Bounds;
            return (r.Right - r.Left) >= b.Width - 2 && (r.Bottom - r.Top) >= b.Height - 2;
        }
        catch { return false; }
    }

    void DrawCalibBox(Graphics g, Rectangle r, Color c, string label)
    {
        try
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            using (Pen p = new Pen(c, 3)) g.DrawRectangle(p, r);
            using (Font f = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold))
            using (Brush bg = new SolidBrush(Color.FromArgb(190, 0, 0, 0)))
            using (Brush fg = new SolidBrush(c))
            {
                SizeF sz = g.MeasureString(label, f);
                float tx = r.X, ty = r.Y - sz.Height - 4;
                if (ty < 2) ty = r.Y + 3;
                if (tx + sz.Width + 8 > g.VisibleClipBounds.Width) tx = r.Right - sz.Width - 8;
                g.FillRectangle(bg, tx, ty, sz.Width + 8, sz.Height + 2);
                g.DrawString(label, f, fg, tx + 4, ty + 1);
            }
        }
        catch { }
    }

void SaveCalibShot(string why){CalSaveScreenshot(why);}


    /* ★ v7.9 自动对齐击杀栏框：扫全屏找「金色名字行」，自己把框挪到那儿。
       依据（你说的那个思路）：击杀栏每一行都有金色名字，而且都在屏幕左侧、垂直等距 ——
       程序全屏扫一遍就能知道它们真实在哪（日志里本来就有「全屏金色文字行」这个诊断）。
       保守原则：只有找到「行数正好 = 当前模式槽位数」且间距均匀时才改；找不到就只写日志、一个参数都不动。 */
    /* ★ v7.9 击杀栏的"名字像素"：我的名字=金色；对手的名字=红色。
       战场里如果是对手击杀（你截图那张就是），整行都是红名 —— 所以必须两种都算，只认金色会找不到行。 */
    static bool IsFeedNamePx(int r, int g, int b)
    {
        if (r >= 225 && g >= 195 && b >= 115 && b <= 180 && (r - b) >= 80 && (g - b) >= 55) return true;   // 金色名字
        if (r >= 150 && (r - g) >= 60 && (r - b) >= 50) return true;                                       // 红色名字
        return false;
    }

    unsafe void AutoAlignFeedBox(string why)
    {
        if(calibrationEditing)return;
        if(CalHasFeed(gameMode)){Log("已使用可视化校准，请在拖动校准窗口调整消息行。");return;}

        try
        {
            Rectangle cap = GetCaptureRect();
            if (cap.Width < 320 || cap.Height < 240) { Log("⚠ 自动对齐：没找到游戏窗口（游戏没开？）"); FlushLog(); return; }
            int sw = cap.Width, sh = cap.Height;
            Bitmap bmp = GetBuf(ref calibBuf, ref calibG, cap.X, cap.Y, sw, sh);
            if (bmp == null) { Log("⚠ 自动对齐：抓屏失败（独占全屏/反外挂挡住？）"); FlushLog(); return; }
            int step = 2;
            int xLimit = Math.Max(240, (int)(sw * 0.50));      // 只看左半屏：击杀栏在左边
            int[] cnt = new int[sh]; int[] xa = new int[sh]; int[] xb = new int[sh];
            for (int y = 0; y < sh; y++) { xa[y] = int.MaxValue; xb[y] = -1; }
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte* p0 = (byte*)bd.Scan0;
                for (int y = 0; y < sh; y++)
                {
                    byte* row = p0 + (long)y * bd.Stride;
                    for (int x = 0; x < xLimit; x += step)
                    {
                        byte* px = row + x * 3;
                        int b = px[0], g = px[1], r = px[2];
                        if (IsFeedNamePx(r, g, b))
                        {
                            cnt[y]++;
                            if (x < xa[y]) xa[y] = x;
                            if (x > xb[y]) xb[y] = x;
                        }
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }
            List<int[]> rows = new List<int[]>();     // 合并连续的金色像素行 → {y0,y1,minX,maxX,像素数}
            int cy0 = -1, cmin = int.MaxValue, cmax = -1, cpix = 0;
            for (int y = 0; y <= sh; y++)
            {
                bool on = (y < sh) && cnt[y] >= 3;
                if (on)
                {
                    if (cy0 < 0) { cy0 = y; cmin = int.MaxValue; cmax = -1; cpix = 0; }
                    cpix += cnt[y];
                    if (xa[y] < cmin) cmin = xa[y];
                    if (xb[y] > cmax) cmax = xb[y];
                }
                else if (cy0 >= 0) { rows.Add(new int[] { cy0, y - 1, cmin, cmax, cpix }); cy0 = -1; }
            }
            List<int[]> cand = new List<int[]>();
            foreach (int[] r in rows)
            {
                int h = r[1] - r[0] + 1;
                if (h < 12 || h > 46) continue;
                // ★ 用「金色像素主簇」重算左右边界：一行里常常夹着零散金光（图标/特效），
                //   直接取最小~最大会把框撑得很宽，所以按 12px 一列做直方图，只取主簇。
                int cols = (sw + 11) / 12;
                int[] cc = new int[cols];
                BitmapData bd2 = bmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    byte* q0 = (byte*)bd2.Scan0;
                    for (int y = r[0]; y <= r[1]; y++)
                    {
                        byte* rowq = q0 + (long)y * bd2.Stride;
                        for (int x = 0; x < xLimit; x += step)
                        {
                            byte* pq = rowq + x * 3;
                            int b2 = pq[0], g2 = pq[1], r2 = pq[2];
                            if (IsFeedNamePx(r2, g2, b2)) cc[x / 12]++;
                        }
                    }
                }
                finally { bmp.UnlockBits(bd2); }
                /* ★ v7.9b 名字区 = 从最左边一段名字文字开始、段内允许 ≤200px 空隙，最多延伸到屏幕左侧 25%。
                   原来用"最密的一簇"，结果把别的金色 UI（一段百来像素宽的碎金字）当成了名字行，
                   于是框被改到完全错误的位置 —— 这就是你按了按钮反而更乱的原因。 */
                int startCol = -1;
                for (int i = 0; i < cols; i++) if (cc[i] > 0) { startCol = i; break; }
                if (startCol < 0) continue;
                int xCap = (int)(sw * 0.25);
                int endCol = startCol, gap = 0;
                for (int i = startCol; i < cols && i * 12 <= xCap; i++)
                {
                    if (cc[i] > 0) { endCol = i; gap = 0; }
                    else { gap += 12; if (gap > 200) break; }
                }
                int mx0 = startCol * 12, mx1 = Math.Min(sw - 1, endCol * 12 + 11);
                if (mx1 - mx0 + 1 < 80) continue;      // 名字行不可能只有几十像素宽
                if (r[4] < 200) continue;              // 像素太少 = 不是名字行
                if (mx0 > sw * 0.10) continue;         // 击杀栏贴着屏幕左边（起点 ≤ 宽的 10%）
                cand.Add(new int[] { r[0], r[1], mx0, mx1, r[4] });
            }
            int need = Math.Max(1, Math.Min(3, slotCount));
            Log("🎯 自动对齐（触发=" + why + "；当前是" + ((gameMode == 1) ? "使命战场" : "多人") + "模式，需要 " + need + " 行）");
            StringBuilder d = new StringBuilder();
            d.Append("   扫到候选名字行（金色=我的名字 / 红色=对手名字）").Append(cand.Count).Append(" 条：");
            for (int i = 0; i < cand.Count && i < 14; i++)
                d.Append("y").Append(cand[i][0]).Append('-').Append(cand[i][1]).Append("(x").Append(cand[i][2]).Append('-').Append(cand[i][3]).Append(") ");
            Log(d.ToString());
            int best = -1; double bestScore = -1e9;
            for (int s = 0; s + need <= cand.Count; s++)
            {
                double gaps = 0; bool ok = true;
                for (int i = 1; i < need; i++)
                {
                    int g0 = cand[s + i][0] - cand[s + i - 1][0];
                    if (g0 < 12 || g0 > 130) { ok = false; break; }
                    gaps += g0;
                }
                if (!ok) continue;
                double avgGap = gaps / Math.Max(1, need - 1), dev = 0, xdev = 0;
                bool aligned = true;
                for (int i = 1; i < need; i++)
                {
                    dev += Math.Abs((cand[s + i][0] - cand[s + i - 1][0]) - avgGap);
                    int dx = Math.Abs(cand[s + i][2] - cand[s][2]);
                    xdev += dx;
                    if (dx > 30) aligned = false;      // ★ 击杀栏每行都左对齐：起点差超过 30px 就不是击杀栏
                }
                if (!aligned) continue;
                // 间距越匀、起点越整齐、越靠左、位置越靠下（击杀栏在屏幕中下部）= 越像击杀栏
                double score = -dev * 3 - xdev - cand[s][2] * 0.05 + (cand[s][0] * 40.0 / Math.Max(1, sh));
                if (score > bestScore) { bestScore = score; best = s; }
            }
            if (best < 0)
            {
                Log("   ⚠ 没找到 " + need + " 行等间距的名字行（金名/红名都算）→ 一个参数都没改。");
                Log("     多半是这一刻击杀栏是空的（名字行还没出现）。建议：进游戏、屏幕上正好有击杀栏内容时再点一次。");
                FlushLog();
                return;
            }
            int[] ys = new int[3];
            int minX = int.MaxValue, maxX = -1, sumH = 0;
            for (int i = 0; i < need; i++)
            {
                int[] r = cand[best + i];
                ys[i] = Math.Max(0, r[0] - 4);
                if (r[2] < minX) minX = r[2];
                if (r[3] > maxX) maxX = r[3];
                sumH += (r[1] - r[0] + 1);
            }
            int gapAvg = (need >= 2) ? (ys[1] - ys[0]) : 45;
            for (int i = need; i < 3; i++) ys[i] = ys[need - 1] + (i - need + 1) * Math.Max(12, gapAvg);
            int rowH2 = Math.Max(20, Math.Min(80, sumH / need + 6));
            int feedX2 = Math.Max(0, minX - 6);
            int feedW2 = Math.Max(80, Math.Min(sw, maxX - minX + 12));
            Log("   旧值：行Y=" + slotY[0] + "/" + slotY[1] + "/" + slotY[2] + " 行高=" + ROW_H + " 左区X=" + FEED_X + " 宽=" + FEED_W);
            for (int i = 0; i < 3; i++) slotY[i] = ys[i];
            ROW_H = rowH2; FEED_X = feedX2; FEED_W = feedW2;
            SaveActiveToMode(); SyncCalibToUI(); WriteConfig(); UpdateBoxOverlay();
            Log("   新值：行Y=" + slotY[0] + "/" + slotY[1] + "/" + slotY[2] + " 行高=" + ROW_H + " 左区X=" + FEED_X + " 宽=" + FEED_W + " → 已保存并生效");
            Log("   （马上拍一张带框的画面给你核对：图里黄框应该正好套住金色名字行）");
            FlushLog();
            ShowToast("🎯 击杀栏框已自动对齐（" + need + " 行）");
            SaveCalibShot("自动对齐后核对");
        }
        catch (Exception ex) { Log("⚠ 自动对齐失败: " + ex.Message); FlushLog(); }
    }
    void ShowCalibPreview(Bitmap b, string file)
    {
        try
        {
            if (shotForm == null || shotForm.IsDisposed) shotForm = new ShotForm();
            shotForm.SetImage(b);
            shotForm.Show();
            shotForm.BringToFront();
            KeepOnTop(shotForm);
            ShowToast("📷 校准截图已存到 输出 文件夹：" + Path.GetFileName(file));
        }
        catch (Exception ex) { Log("⚠ 预览窗口显示失败（截图已经存好了）: " + ex.Message); }
    }

    /* ==================== 配置 ==================== */
    /* 把"当前模式"的那套框装载到生效值 */
    void ApplyModeToActive()
    {
        
if (gameMode == 1)
        {
            FEED_X = brFeedX; FEED_W = brFeedW; ROW_H = brRowH; slotCount = brSlotCount;
            SAMPLE_MS = brSampleMs; ENTER_CONFIRM = brEnterConfirm; TRIGGER_CD = brTriggerCd;
            try { ApplyTickInterval(); } catch { }
            killSound = brKillSound; multiSound = brKillSound;   // ★ v8.0 战场不再有连杀音效：红叉连杀也播击杀音效
            killVol = brKillVol; multiVol = brMultiVol;
            
for (int i = 0; i < 3; i++) slotY[i] = brSlotY[i];
        
}
        
else
        {
            FEED_X = mpFeedX; FEED_W = mpFeedW; ROW_H = mpRowH; slotCount = mpSlotCount;
            SAMPLE_MS = mpSampleMs; ENTER_CONFIRM = mpEnterConfirm; TRIGGER_CD = mpTriggerCd;
            try { ApplyTickInterval(); } catch { }
            killSound = multiSound = mpKillSound;
            killVol = multiVol = mpKillVol;
            
for (int i = 0; i < 3; i++) slotY[i] = mpSlotY[i];
        
}
        SyncCalibToUI();
        WriteConfig();
    
}
    /* 把生效值存回"当前模式"的存档（校准改动后调用） */
    void SaveActiveToMode()
    {
        
if (gameMode == 1)
        {
            brFeedX = FEED_X; brFeedW = FEED_W; brRowH = ROW_H; brSlotCount = slotCount;
            brSampleMs = SAMPLE_MS; brEnterConfirm = ENTER_CONFIRM; brTriggerCd = TRIGGER_CD;
            brKillSound = killSound; brMultiSound = multiSound; brKillVol = killVol; brMultiVol = multiVol;
            
for (int i = 0; i < 3; i++) brSlotY[i] = slotY[i];
        
}
        
else
        {
            mpFeedX = FEED_X; mpFeedW = FEED_W; mpRowH = ROW_H; mpSlotCount = slotCount;
            mpSampleMs = SAMPLE_MS; mpEnterConfirm = ENTER_CONFIRM; mpTriggerCd = TRIGGER_CD;
            mpKillSound = killSound; mpKillVol = killVol; multiSound = killSound; multiVol = killVol;
            
for (int i = 0; i < 3; i++) mpSlotY[i] = slotY[i];
        
}
    
}
    /* 切换模式：先存旧的，再装载新的；另一个模式的检测立刻失效 */

    void SwitchMode(int m)
    {
        if(calibrationEditing)return;

        m = (m == 1) ? 1 : 0;
        
if (m == gameMode) return;
        CommitSoundBoxesSilent();     // 界面上刚改、还没回车确认的音效也一起收进当前模式，别白改
        SaveActiveToMode();
        StopModeAudio("切换游戏模式");
        gameMode = m;
        ApplyModeToActive();
        UpdateSoundTitle();
        ResetDetectionState();
        UpdateBoxOverlay();
        ApplyConfigToUI();     // ★ v3.14：切换模式后必须刷新界面，否则"破甲/图标2"两组在全灰状态不会解锁
        // ★ v5.6：三杀 BGM 只属于多人模式，切到使命战场就把它停掉、人头清零
        if (gameMode == 1 && bgmPlaying) StopBgm("已切到使命战场模式（BGM 只在多人模式用）");
        if (gameMode == 1 && ultRunning) { ultRunning = false; StopUltAudio("已切到使命战场"); }   // ★ v6.0 终极技能也只多人
        myKillCount = 0;
        UpdateBgmLabel();
        
if (calBoxesShown) UpdateBoxOverlay();
        
Log("  当前时序: 采样=" + SAMPLE_MS + "ms 进入确认=" + ENTER_CONFIRM + "帧 冷却=" + TRIGGER_CD + "ms");
        Log("===== 已切换到" + (gameMode == 1 ? "使命战场模式（击杀栏 + 破甲图标提示）" : "多人模式（仅击杀栏）") + " =====");
        
Log("  当前生效框: 左区X=" + FEED_X + " 宽=" + FEED_W + "  行1Y=" + slotY[0] + " 行2Y=" + slotY[1] + " 行3Y=" + slotY[2] + " 行高=" + ROW_H);
        FlushLog();
    
}

    void LoadConfigCore()
    {
        
try
        {
            
if (!File.Exists(cfgPath)) return;
            foreach (string raw in cfgInputLines ?? File.ReadAllLines(cfgPath, Encoding.UTF8))
            {
                
string line = raw.Trim();
                
if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                
int i = line.IndexOf('=');
                
if (i <= 0) continue;
                
string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                // ★ 去掉行内注释：以前 "采样间隔毫秒=15   # 说明" 这种写法整串都会被当值，导致该项设置被忽略
                int hash = v.IndexOf(" #");
                if (hash < 0) hash = v.IndexOf("\t#");
                if (hash > 0) v = v.Substring(0, hash).Trim();
                else if (v.StartsWith("#")) v = "";
                
                
                // ★ v6.0 终极技能：每个技能一套（终极技能N_名称 / _台词 / _台词音量 / _音乐 / _音乐音量 / _循环 / _启用）
                if (k.StartsWith("终极技能") && k.Length > 5 && k[4] != '_' )
                {
                    int us = k.IndexOf('_');
                    int ui2;
                    if (us >= 5 && int.TryParse(k.Substring(4, us - 4), out ui2) && ui2 >= 1 && ui2 <= ULT_MAX)
                    {
                        string field = k.Substring(us + 1);
                        int iv2;
                        if (field == "名称") ultName[ui2] = v;
                        else if (field == "台词") ultVoice[ui2] = (v ?? "").Trim();   // ★ v7.1 整串原样存（可能是 A|B|C 多条）；粘连修复交给 SplitVoiceList 逐条做
            else if (field == "台词模式")                                  // ★ v7.1 多条台词：固定/随机/顺序
            {
                string m = (v ?? "").Trim();
                ultVoiceMode[ui2] = (m == "随机" || m == "1") ? 1 : ((m == "顺序" || m == "2") ? 2 : 0);
            }
            else if (field == "台词选第几条") { if (int.TryParse(v, out iv2)) ultVoicePick[ui2] = Math.Max(1, Math.Min(VOICE_MAX, iv2)); }
                        else if (field == "台词音量") { if (int.TryParse(v, out iv2)) ultVoiceVol[ui2] = Math.Max(0, Math.Min(100, iv2)); }
                        else if (field == "音乐") ultMusic[ui2] = CleanUltPath(v);
                        else if (field == "音乐音量") { if (int.TryParse(v, out iv2)) ultMusicVol[ui2] = Math.Max(0, Math.Min(100, iv2)); }
                        else if (field == "循环") ultLoop[ui2] = (v != "0" && v.ToLower() != "false") ? 1 : 0;
                        else if (field == "启用") ultUse[ui2] = (v != "0" && v.ToLower() != "false") ? 1 : 0;
                        continue;
                    }
                }
                if (ReadMpProgressSetting(k, v)) continue;
                int iv;
switch (k)
                {
                    case "战场仅游戏前台": battleForegroundOnly=(v!="0");break;
                    case "战场参考宽": if(int.TryParse(v,out iv))battleReferenceW=Math.Max(640,iv);break;
                    case "战场参考高": if(int.TryParse(v,out iv))battleReferenceH=Math.Max(480,iv);break;
                    
case "多人爆头音效": mpHeadshotSound=v; break;
case "多人爆头音量": if(int.TryParse(v,out iv))mpHeadshotVolume=Math.Max(0,Math.Min(100,iv)); break;
case "多人勋章启用": mpMedalEnabled=v=="1" || v.Equals("true",StringComparison.OrdinalIgnoreCase); break;
case "多人勋章音效": mpMedalSound=v; break;
case "多人勋章音量": if(int.TryParse(v,out iv))mpMedalVolume=Math.Max(0,Math.Min(ArmorAudio.MaxLiveVolume,iv)); break;
case "击杀音效": mpKillSound = v; 
break;
                    
case "连杀音效": /* 兼容旧配置：统一采用击杀音效 */ 
break;
                    
case "启用声音": soundEnabled = (v != "0" && v.ToLower() != "false"); 
break;
                    
case "保存调试图片": saveDebugImgs = (v.Trim() == "1" || v.Trim().ToLower() == "true"); 
break;

case "采样间隔毫秒": if (int.TryParse(v, out iv)) mpSampleMs = Math.Max(10, Math.Min(200, iv)); 
break;
                    
case "左区金色阈值": if (int.TryParse(v, out iv)) A_ROW = iv; 
break;
                    
case "战场击杀音效": brKillSound = v; break;
                    case "战场爆头音效": brHeadshotSound=v; break;
                    case "战场爆头音量": if(int.TryParse(v,out iv))brHeadshotVolume=Math.Max(0,Math.Min(100,iv)); break;
                    // ---- ★ v5.0 每个音效位的音量 0~100 ----
                    case "击杀音效音量": if (int.TryParse(v, out iv)) mpKillVol = Math.Max(0, Math.Min(100, iv)); break;
                    case "连杀音效音量": break; // 旧键不再覆盖统一音量
                    case "战场击杀音效音量": if (int.TryParse(v, out iv)) brKillVol = Math.Max(0, Math.Min(100, iv)); break;
                    case "战场击倒音效音量": case "战场连杀音效音量": if (int.TryParse(v, out iv)) knockVol = Math.Max(0, Math.Min(100, iv)); break;
                    case "破甲音效音量": if (int.TryParse(v, out iv)) iconVol = Math.Max(0, Math.Min(100, iv)); break;
                    case "图标2音乐音量": if (int.TryParse(v, out iv)) icon2Vol = Math.Max(0, Math.Min(100, iv)); break;
                    case "战场击倒音效": case "战场连杀音效": knockSound = v; break;   // ★ v8.0 兼容旧键名
                    case "行数": if (int.TryParse(v, out iv)) mpSlotCount = Math.Max(1, Math.Min(3, iv)); break;
                    case "战场行数": if (int.TryParse(v, out iv)) brSlotCount = Math.Max(1, Math.Min(3, iv)); break;
                    case "模式": gameMode = (v.IndexOf("战场") >= 0 || v == "1") ? 1 : 0; 
break;
                    
case "左区X": if (int.TryParse(v, out iv)) mpFeedX = Math.Max(0, iv); 
break;
                    
case "战场左区X": if (int.TryParse(v, out iv)) brFeedX = Math.Max(0, iv); 
break;
                    
case "左区宽": if (int.TryParse(v, out iv)) mpFeedW = Math.Max(40, iv); 
break;
                    
case "战场左区宽": if (int.TryParse(v, out iv)) brFeedW = Math.Max(40, iv); 
break;
                    
case "行1Y": if (int.TryParse(v, out iv)) mpSlotY[0] = iv; 
break;
                    
case "战场行1Y": if (int.TryParse(v, out iv)) brSlotY[0] = iv; 
break;
                    
case "行2Y": if (int.TryParse(v, out iv)) mpSlotY[1] = iv; 
break;
                    
case "战场行2Y": if (int.TryParse(v, out iv)) brSlotY[1] = iv; 
break;
                    
case "行3Y": if (int.TryParse(v, out iv)) mpSlotY[2] = iv; 
break;
                    
case "战场行3Y": if (int.TryParse(v, out iv)) brSlotY[2] = iv; 
break;
                    
case "行高": if (int.TryParse(v, out iv)) mpRowH = Math.Max(10, Math.Min(120, iv)); 
break;
                    
case "战场行高": if (int.TryParse(v, out iv)) brRowH = Math.Max(10, Math.Min(120, iv)); 
break;
                    
case "金色进入阈值": if (int.TryParse(v, out iv)) GOLD_ENTER = Math.Max(40, iv); 
break;
                    
case "金色退出阈值": if (int.TryParse(v, out iv)) GOLD_EXIT = Math.Max(10, iv); 
break;
                    
case "进入确认帧数": if (int.TryParse(v, out iv)) mpEnterConfirm = Math.Max(1, Math.Min(60, iv)); 
break;
                    case "战场进入确认帧数": if (int.TryParse(v, out iv)) brEnterConfirm = Math.Max(1, Math.Min(60, iv)); break;
                    case "触发冷却毫秒": if (int.TryParse(v, out iv)) mpTriggerCd = Math.Max(100, iv); break;
                    case "战场触发冷却毫秒": if (int.TryParse(v, out iv)) brTriggerCd = Math.Max(100, iv); break;
                    case "战场采样间隔毫秒": if (int.TryParse(v, out iv)) brSampleMs = Math.Max(10, Math.Min(200, iv)); break;
                    case "多人进入确认帧数": if (int.TryParse(v, out iv)) mpEnterConfirm = Math.Max(1, Math.Min(60, iv)); break;
                    
case "名字区宽": if (int.TryParse(v, out iv)) NAME_ZONE_W = Math.Max(10, Math.Min(280, iv)); 
break;
                    
case "行首金阈值": if (int.TryParse(v, out iv)) LEFT_GOLD_ENTER = Math.Max(5, iv); 
break;
                    
case "行首金退出阈值": if (int.TryParse(v, out iv)) LEFT_GOLD_EXIT = Math.Max(1, iv); 
break;
                    
case "再次武装毫秒": if (int.TryParse(v, out iv)) ARM_MS = Math.Max(0, Math.Min(3000, iv));   // ★ v5.4：允许 0（只有内部 2 帧底限），连杀太快也不会漏 
break;
                    // ----- 图标提示 -----
                    case "图标提示": iconEnabled = (v != "0" && v.ToLower() != "false"); 
break;
                    
case "图标音效": iconSound = v; 
break;
                    
case "图标X": if (int.TryParse(v, out iv)) iconRoiX = iv; 
break;
                    
case "图标Y": if (int.TryParse(v, out iv)) iconRoiY = iv; 
break;
                    
case "图标宽": if (int.TryParse(v, out iv)) iconRoiW = Math.Max(60, iv); 
break;
                    
case "图标高": if (int.TryParse(v, out iv)) iconRoiH = Math.Max(60, iv); 
break;
                    
case "破甲图标框微调": nudgeIconBox = (v.Trim() == "1" || v.IndexOf("图标") >= 0); break;   // ★ v7.6
                    case "图标最小间隔毫秒": if (int.TryParse(v, out iv)) ICON_MIN_GAP_MS = Math.Max(100, iv); 
break;
                    case "图标消失判定毫秒": if (int.TryParse(v, out iv)) ICON_GONE_MS = Math.Max(60, Math.Min(3000, iv)); break;   // ★ v7.8 框状态重置的 CD 
break;
                    // ----- 图标2（使命战场专属：出现后延迟播放音乐）-----
                    // ----- 判定方式（v4.0：准星击杀标记 / 左侧击杀栏）-----
                    case "判定方式": killMethod = (v.IndexOf("栏") >= 0) ? 1 : (v.IndexOf("两者") >= 0 || v.IndexOf("都") >= 0) ? 2 : (v == "1" ? 1 : 0); break;
                    case "多人仅游戏前台": mpForegroundOnly=(v!="0"); break;
                    case "战场判定方式": brKillMethod = (v.IndexOf("标记") >= 0 || v.IndexOf("图标") >= 0) ? 0 : (v.IndexOf("两者") >= 0 || v.IndexOf("都") >= 0) ? 2 : 1; break;
                    case "标记X偏移": if (int.TryParse(v, out iv)) markOffX = Math.Max(-1000, Math.Min(1000, iv)); break;
                    case "标记Y偏移": if (int.TryParse(v, out iv)) markOffY = Math.Max(-1000, Math.Min(1000, iv)); break;
                    case "标记框宽": if (int.TryParse(v, out iv)) markW = Math.Max(60, Math.Min(600, iv)); break;
                    case "标记框高": if (int.TryParse(v, out iv)) markH = Math.Max(60, Math.Min(600, iv)); break;
                    case "标记臂阈值": if (int.TryParse(v, out iv)) MARK_ARM_MIN = Math.Max(8, Math.Min(500, iv)); break;
                    case "标记中心上限": if (int.TryParse(v, out iv)) MARK_CENTER_MAX = Math.Max(0, Math.Min(500, iv)); break;
                    case "标记确认帧数": if (int.TryParse(v, out iv)) MARK_CONFIRM = Math.Max(1, Math.Min(10, iv)); break;
                    case "双通道配对毫秒": if (int.TryParse(v, out iv)) MARK_PAIR_MS = Math.Max(100, Math.Min(2000, iv)); break;
                    case "同一击杀窗口毫秒": if (int.TryParse(v, out iv)) DUAL_PAIR_MS = Math.Max(0, Math.Min(2000, iv)); break;
                    case "红叉采样毫秒": if (int.TryParse(v, out iv)) MARK_SAMPLE_MS = Math.Max(4, Math.Min(200, iv)); break;
                    case "满列换行检测": shiftDetectEnabled = (v == "1" || v.ToLower() == "true" || v.IndexOf("开") >= 0); break;
                    case "双通道冷却毫秒": if (int.TryParse(v, out iv)) DUAL_COOLDOWN_MS = Math.Max(30, Math.Min(2000, iv)); break;
                    // ---- 满列换行检测（击杀栏 3 行全是我时，用右侧被杀者红字变化认新击杀）----
                    case "受害区X": if (int.TryParse(v, out iv)) victimX = Math.Max(0, iv); break;
                    case "受害区宽": if (int.TryParse(v, out iv)) victimW = Math.Max(60, iv); break;
                    case "红字变化阈值": { double dv5; if (double.TryParse(v, out dv5)) VICTIM_CHANGE_RATIO = Math.Max(0.05, Math.Min(0.9, dv5)); break; }
                    case "红字最小像素": if (int.TryParse(v, out iv)) VICTIM_MIN_PX = Math.Max(20, iv); break;
            case "死亡判红字最小": if (int.TryParse(v, out iv)) deathRedMin = Math.Max(20, iv); break;   // ★ v6.9.3 死亡判定的红字门槛（左半）
            case "死亡判右金最小": if (int.TryParse(v, out iv)) deathRightGoldMin = Math.Max(10, iv); break;   // ★ v6.9.4 死亡判定的右侧金色门槛
            // ----- ★ v7.0 阵亡回放死亡判定（仅多人模式）-----
            case "阵亡回放死亡判定": deathReplayEnabled = (v != "0" && v.ToLower() != "false"); break;
            case "阵亡回放模板": deathReplayTemplateFile = v; break;
            case "阵亡回放X": if (int.TryParse(v, out iv)) deathReplayX = Math.Max(0, iv); break;
            case "阵亡回放Y": if (int.TryParse(v, out iv)) deathReplayY = Math.Max(0, iv); break;
            case "阵亡回放宽": if (int.TryParse(v, out iv)) deathReplayW = Math.Max(40, iv); break;
            case "阵亡回放高": if (int.TryParse(v, out iv)) deathReplayH = Math.Max(20, iv); break;
            case "阵亡回放匹配阈值": { double dvd; if (double.TryParse(v, out dvd)) DEATH_REPLAY_MIN = Math.Max(0.3, Math.Min(0.99, dvd)); break; }
            case "阵亡回放确认次数": if (int.TryParse(v, out iv)) DEATH_REPLAY_CONFIRM = Math.Max(1, Math.Min(10, iv)); break;
            case "阵亡回放最小间隔毫秒": if (int.TryParse(v, out iv)) DEATH_REPLAY_GAP = Math.Max(500, iv); break;
            case "阵亡回放扫描毫秒": if (int.TryParse(v, out iv)) DEATH_REPLAY_SCAN_MS = Math.Max(60, Math.Min(2000, iv)); break;
            case "击杀栏死亡判定": killbarDeathEnabled = (v == "1" || v.ToLower() == "true" || v.IndexOf("开") >= 0); break;
                    case "图标2提示": icon2Enabled = (v != "0" && v.ToLower() != "false"); break;
                    case "图标2音乐": icon2Sound = v; break;
                    case "图标2最小间隔毫秒": if (int.TryParse(v, out iv)) ICON2_MIN_GAP_MS = Math.Max(500, iv); break;
                    // ----- v5.6 三杀 BGM（多人模式专属）-----
                    case "三杀音乐": bgmPath = v; break;
                    case "三杀音乐音量": if (int.TryParse(v, out iv)) bgmVol = Math.Max(0, Math.Min(100, iv)); break;
                    case "三杀音乐启用": bgmEnabled = (v != "0" && v.ToLower() != "false"); break;
                    case "三杀音乐循环": bgmLoop = (v != "0" && v.ToLower() != "false"); break;
                    case "三杀判定秒数": if (int.TryParse(v, out iv)) bgmWindowSec = Math.Max(2, Math.Min(120, iv)); break;
                    case "三杀需击杀数": if (int.TryParse(v, out iv)) bgmNeedKills = Math.Max(2, Math.Min(10, iv)); break;
                    case "三杀暂停仍自动播": bgmPauseAutoStart = (v == "1" || v.ToLower() == "true" || v.IndexOf("开") >= 0); break;   // ★ v7.1
                    case "预留1": ph1 = v; break;
                    case "预留2": ph2 = v; break;
                    // ----- v6.0 终极技能（多人专属）全局设置 -----
                    case "终极技能_当前": if (int.TryParse(v, out iv)) ultSkillIndex = Math.Max(1, Math.Min(ULT_MAX, iv)); break;
                    case "终极技能_启用": ultEnabled = (v != "0" && v.ToLower() != "false"); break;
            // ★ v6.8.2 释放键可配置：万一游戏里不是 X、或你改了键位，就在这里改
            case "终极技能_用按键触发": ultUseKeyTrigger = (v != "0" && v.ToLower() != "false"); break;
            case "终极技能_按键": { int vk2 = ParseKeyName(v); if (vk2 > 0) ultKeyVk = vk2; break; }
            case "终极技能_调试提示音": ultDebugBeep = (v == "1" || v.ToLower() == "true"); break;
                    case "终极技能_框X": if (int.TryParse(v, out iv)) ultX = iv; break;
                    case "终极技能_框Y": if (int.TryParse(v, out iv)) ultY = iv; break;
                    case "终极技能_框宽": if (int.TryParse(v, out iv)) ultW = Math.Max(20, Math.Min(600, iv)); break;
                    case "终极技能_框高": if (int.TryParse(v, out iv)) ultH = Math.Max(20, Math.Min(600, iv)); break;
                    case "终极技能_采样毫秒": if (int.TryParse(v, out iv)) ultSampleMs = Math.Max(30, Math.Min(2000, iv)); break;
                    case "终极技能_确认帧数": if (int.TryParse(v, out iv)) ultConfirm = Math.Max(1, Math.Min(10, iv)); break;
                    case "终极技能_满格阈值": { double dvu; if (double.TryParse(v, out dvu)) ultFullThr = Math.Max(0.3, Math.Min(1.0, dvu)); break; }
                    case "终极技能_结束阈值": { double dvu; if (double.TryParse(v, out dvu)) ultEndThr = Math.Max(0.0, Math.Min(0.8, dvu)); break; }
                    case "终极技能_开始判定幅度": { double dvu; if (double.TryParse(v, out dvu)) ultDropThr = Math.Max(0.02, Math.Min(0.6, dvu)); break; }
                    case "预留3": ph3 = v; break;
                    case "终极技能_满格差异上限": { double dvu; if (double.TryParse(v, out dvu)) ultDiffFullThr = Math.Max(0.02, Math.Min(0.5, dvu)); break; }
                    case "终极技能_开始变化下限": { double dvu; if (double.TryParse(v, out dvu)) ultDiffMoveThr = Math.Max(0.05, Math.Min(0.9, dvu)); break; }
                    case "终极技能_空差异上限": { double dvu; if (double.TryParse(v, out dvu)) ultDiffEmptyThr = Math.Max(0.02, Math.Min(0.5, dvu)); break; }
                    case "终极技能_稳定容差": { double dvu; if (double.TryParse(v, out dvu)) ultStableTol = Math.Max(0.01, Math.Min(0.5, dvu)); break; }
                    case "终极技能_单帧最大变化": { double dvu; if (double.TryParse(v, out dvu)) ultJumpTol = Math.Max(0.02, Math.Min(0.9, dvu)); break; }
                    case "终极技能_最大持续秒数": if (int.TryParse(v, out iv)) ultMaxRunMs = Math.Max(1, Math.Min(120, iv)) * 1000; break;
            case "终极技能_走光比例": { double dvu; if (double.TryParse(v, out dvu)) ultRingKeepRatio = Math.Max(0.05, Math.Min(0.9, dvu)); break; }
            case "终极技能_走光亮度降幅": { double dvu; if (double.TryParse(v, out dvu)) ultLumDropMin = Math.Max(0.05, Math.Min(0.6, dvu)); break; }
            case "省屏阈值毫秒": { double dvu; if (double.TryParse(v, out dvu)) capSlowThrMs = Math.Max(2, Math.Min(200, dvu)); break; }
            case "终极技能_图标在场阈值": { double dvu; if (double.TryParse(v, out dvu)) ultIconPresentThr = Math.Max(0.1, Math.Min(0.9, dvu)); break; }
            case "终极技能_结束停台词": ultStopVoiceOnEnd = (v == "0" || v.ToLower() == "false") ? 0 : 1; break;
                
}
            
}
        
}
        
catch { throw; }
        brKillMethod=0;
        ApplyModeToActive();
     // 把当前模式的那套框装载为生效值
        if (string.IsNullOrEmpty(multiSound)) multiSound = killSound;
    
}
    void LoadConfig()
    {
        lock(ultStateLock)lock(mpStateLock)
        {
            var saved=new Dictionary<System.Reflection.FieldInfo,object>();
            foreach(var f in typeof(KillSoundApp).GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public))
            {Type type=f.FieldType;if(type.IsPrimitive || type==typeof(string) || type.IsArray && (type.GetElementType().IsPrimitive || type.GetElementType()==typeof(string))){object v=f.GetValue(this);saved[f]=v is Array?((Array)v).Clone():v;}}
            bool resume=enabled;enabled=false;cfgLoading=true;
            try
            {
                LoadConfigCore();
                // Older configurations shared the multiplayer headshot settings.
                if(brHeadshotSound==null)brHeadshotSound=mpHeadshotSound;
                if(brHeadshotVolume<0)brHeadshotVolume=mpHeadshotVolume;
            }
            catch
            {
                foreach(var kv in saved)
                {if(kv.Key.IsInitOnly && kv.Value is Array){Array dst=(Array)kv.Key.GetValue(this);Array.Copy((Array)kv.Value,dst,dst.Length);}else if(!kv.Key.IsInitOnly)kv.Key.SetValue(this,kv.Value);}
                throw;
            }
            finally{cfgLoading=false;enabled=resume;}
        }
    }

    void WriteConfig()
    {
        if(cfgLoading || cfgReloading)return;
        MaybeWarmSounds();

        
try
        {
            // 【诊断】框值一旦异常就把调用栈写进日志，直接指出是谁写坏的
            try
            {
                if (mpFeedW < 30 || mpRowH < 15)
                {
                    Log("⚠ 框值异常(多人 " + mpFeedX + "/" + mpFeedW + "/" + mpSlotY[0] + "/" + mpRowH + "，战场 " + brFeedX + "/" + brFeedW + ") 正在写盘。调用栈：" + Environment.NewLine + new System.Diagnostics.StackTrace(true).ToString());
                    FlushLog();
                }
            }
            catch { }
            StringBuilder sb = new StringBuilder();
            
sb.AppendLine("# ===== 击杀音效助手 配置文件（界面里改更方便）=====");
            
sb.AppendLine("[声音]");
            sb.AppendLine("# v10 战场局部形状识别；切出游戏或暂停后不触发");
            sb.AppendLine("战场仅游戏前台="+(battleForegroundOnly?"1":"0"));
            sb.AppendLine("战场参考宽="+battleReferenceW);
            sb.AppendLine("战场参考高="+battleReferenceH);
            
sb.AppendLine("击杀音效=" + mpKillSound);
            WriteMpProgressSettings(sb);
            sb.AppendLine("多人爆头音效="+mpHeadshotSound);
            sb.AppendLine("多人爆头音量="+mpHeadshotVolume);
            sb.AppendLine("多人勋章启用="+(mpMedalEnabled?"1":"0"));
            sb.AppendLine("多人勋章音效="+mpMedalSound);
            sb.AppendLine("多人勋章音量="+mpMedalVolume);
            
            sb.AppendLine("# ---- 使命战场模式的音效（和多人完全分开）----");
            sb.AppendLine("战场击杀音效=" + brKillSound);
            sb.AppendLine("战场爆头音效="+brHeadshotSound);
            sb.AppendLine("战场爆头音量="+brHeadshotVolume);
            sb.AppendLine("# ★ v8.0 战场击倒音效：击杀栏里「我的击杀」那一行、行尾有倒地标识时播它（没有标识就什么都不播）");
            sb.AppendLine("战场击倒音效=" + knockSound);
            sb.AppendLine("# 倒地标识模板图（从游戏里裁的小图标，放在程序目录里）");
            sb.AppendLine("# 倒地标识在行内的横向搜索带（v9.0：图标锚点实测x320~411，260~470已留余量；击倒不响就放宽，普通击杀还响就收窄）");
            sb.AppendLine("# 那一行出现后，多少毫秒内反复检查倒地标识（你有「击倒后就是击杀」，窗口长一点更保险）");
            sb.AppendLine("# 倒地标识匹配阈值（v9.0：0.85 实测最好——淡入帧最低0.857、普通击杀行最高0.813；有图标却不响调低到0.82，没图标也响调高到0.88）");
            
sb.AppendLine("# ---- 每个音效位的音量（0~100，界面上的滑条就是改这里）----");
            sb.AppendLine("击杀音效音量=" + mpKillVol);
            sb.AppendLine("战场击杀音效音量=" + brKillVol);
            sb.AppendLine("战场击倒音效音量=" + knockVol);
            sb.AppendLine("破甲音效音量=" + iconVol);
            sb.AppendLine("图标2音乐音量=" + icon2Vol);
            sb.AppendLine("启用声音=" + (soundEnabled ? "1" : "0"));
            sb.AppendLine("# 调试图片开关（倒地行/击杀截图/阵亡回放等诊断图）：0=不存图（发行默认，省空间），1=存图（自己排查 bug 用）");
            sb.AppendLine("保存调试图片=" + (saveDebugImgs ? "1" : "0"));
            
sb.AppendLine("[检测]");
            
sb.AppendLine("采样间隔毫秒=" + mpSampleMs + "        # 多人：越小触发越快（10≈很快，15≈稳，20≈更省CPU）");
            
sb.AppendLine("# ===== 检测区域与击杀栏三行（2560x1440实测校准）=====");
            
sb.AppendLine("# 行1=最新击杀那一行，行3=最旧那一行；每行高度=行高");
            
sb.AppendLine("模式=" + (gameMode == 1 ? "使命战场" : "多人"));
            
sb.AppendLine("# ---- 多人模式的击杀栏框 ----");
            
sb.AppendLine("左区X=" + mpFeedX);
            
sb.AppendLine("左区宽=" + mpFeedW);
            
sb.AppendLine("行1Y=" + mpSlotY[0]);
            
sb.AppendLine("行2Y=" + mpSlotY[1]);
            
sb.AppendLine("行3Y=" + mpSlotY[2]);
            
sb.AppendLine("行高=" + mpRowH);
            sb.AppendLine("行数=" + mpSlotCount);
            
sb.AppendLine("# ---- 使命战场模式的击杀栏框（战场击杀栏位置不同，单独一套）----");
            
sb.AppendLine("战场左区X=" + brFeedX);
            
sb.AppendLine("战场左区宽=" + brFeedW);
            
sb.AppendLine("战场行1Y=" + brSlotY[0]);
            
sb.AppendLine("战场行2Y=" + brSlotY[1]);
            
sb.AppendLine("战场行3Y=" + brSlotY[2]);
            
sb.AppendLine("战场行高=" + brRowH);
            sb.AppendLine("战场行数=" + brSlotCount);
            
sb.AppendLine("# 某行内金色像素数超过【进入】阈值算该行是我的击杀；低于【退出】阈值才算离开（防抖）");
            
sb.AppendLine("金色进入阈值=" + GOLD_ENTER);
            
sb.AppendLine("金色退出阈值=" + GOLD_EXIT);
            
sb.AppendLine("# 防抖：连续N帧达标才算【进入金色】（离开金色固定 2 帧，不可调，调了会误触发）");
            
sb.AppendLine("进入确认帧数=" + mpEnterConfirm);
            sb.AppendLine("触发冷却毫秒=" + mpTriggerCd);
            sb.AppendLine("战场进入确认帧数=" + brEnterConfirm);
            sb.AppendLine("战场采样间隔毫秒=" + brSampleMs);
            sb.AppendLine("战场触发冷却毫秒=" + brTriggerCd);
            
sb.AppendLine("# 敌我识别：只有金色出现在【行首名字区】才算我击杀（我杀人时金色在最左边）");
            
sb.AppendLine("名字区宽=" + NAME_ZONE_W);
            
sb.AppendLine("行首金阈值=" + LEFT_GOLD_ENTER);
            
sb.AppendLine("行首金退出阈值=" + LEFT_GOLD_EXIT);
            
sb.AppendLine("# 防闪烁：某行金色消失后，要过这么多毫秒才允许把【再次变金】当成新击杀");
            
sb.AppendLine("再次武装毫秒=" + ARM_MS);
            
sb.AppendLine("# ===== 图标提示（使命战场：检测到指定图标就播放音效）=====");
            
sb.AppendLine("图标提示=" + (iconEnabled ? "1" : "0"));
            
sb.AppendLine("图标音效=" + iconSound);
            
sb.AppendLine("# 图标常出现的小区域（只扫这块，快；Ctrl+Alt+W 显示的第四个框就是它）");
            
sb.AppendLine("图标X=" + iconRoiX);
            
sb.AppendLine("图标Y=" + iconRoiY);
            
sb.AppendLine("图标宽=" + iconRoiW);
            
sb.AppendLine("图标高=" + iconRoiH);
            
sb.AppendLine("# ★ v7.6 微调目标：1 = Ctrl+Alt+方向键 调【破甲图标框】（战场页④里那个勾选框就是它），0 = 调击杀栏框");
            sb.AppendLine("破甲图标框微调=" + (nudgeIconBox ? "1" : "0"));
            sb.AppendLine("# ★ v7.8 框状态重置的 CD：最后一次看到图标后多久算「图标没了」（越小重置越快，但太小可能把还在的图标误判成新的）");
            sb.AppendLine("图标消失判定毫秒=" + ICON_GONE_MS);
            sb.AppendLine("图标最小间隔毫秒=" + ICON_MIN_GAP_MS);
            sb.AppendLine("# ===== 判定方式（多人模式 v4.0 起默认用「准星击杀标记」）=====");
            sb.AppendLine("# 判定方式可填：准星击杀标记 ／ 击杀栏 ／ 两者都用");
            sb.AppendLine("多人仅游戏前台="+(mpForegroundOnly?"1":"0"));
            sb.AppendLine("判定方式=" + (killMethod == 0 ? "准星击杀标记" : killMethod == 1 ? "击杀栏" : "两者都用"));
            sb.AppendLine("战场判定方式=" + (brKillMethod == 0 ? "准星击杀标记" : brKillMethod == 1 ? "击杀栏" : "两者都用"));
            sb.AppendLine("# 标记框相对屏幕正中的偏移（一般 0 就行）；标记框默认 120x120 围着准星");
            sb.AppendLine("标记X偏移=" + markOffX);
            sb.AppendLine("标记Y偏移=" + markOffY);
            sb.AppendLine("标记框宽=" + markW);
            sb.AppendLine("标记框高=" + markH);
            sb.AppendLine("# 每段红杠至少这么多像素（实测击杀瞬间 170~193）；中心空洞最多这么多（实测 0）");
            sb.AppendLine("标记臂阈值=" + MARK_ARM_MIN);
            sb.AppendLine("标记中心上限=" + MARK_CENTER_MAX);
            sb.AppendLine("标记确认帧数=" + MARK_CONFIRM);
            sb.AppendLine("# 两者都用时，红叉和击杀栏信号相差多少毫秒内算同一次击杀（配对窗口）");
            sb.AppendLine("双通道配对毫秒=" + MARK_PAIR_MS);
            sb.AppendLine("# 同一击杀窗口：另一个通道在这段时间内响过就不重复响（0=关闭这个判断）");
            sb.AppendLine("同一击杀窗口毫秒=" + DUAL_PAIR_MS);
            sb.AppendLine("# 红叉采样间隔(ms)：红叉有独立快节拍，和击杀栏互不拖慢（4~8 很快，越小越费 CPU）");
            sb.AppendLine("红叉采样毫秒=" + MARK_SAMPLE_MS);
            sb.AppendLine("# 满列换行检测（用右侧红字变化认新击杀）：默认关闭，实战实测会误报；想试可改 1");
            sb.AppendLine("满列换行检测=" + (shiftDetectEnabled ? "1" : "0"));
            sb.AppendLine("# 两者都用时的冷却毫秒（双通道靠配对防重复，所以可以设得很短，快速连杀不会被吃掉）");
            sb.AppendLine("双通道冷却毫秒=" + DUAL_COOLDOWN_MS);
            sb.AppendLine("# 满列换行检测：击杀栏 3 行全是我时，用右侧被杀者红字变化认新击杀");
            sb.AppendLine("受害区X=" + victimX + "              # 右侧被杀者名字（红字）大概从哪个 x 开始");
            sb.AppendLine("受害区宽=" + victimW);
            sb.AppendLine("红字变化阈值=" + VICTIM_CHANGE_RATIO.ToString("0.00") + "        # 一行红字变化超过这个比例才算换了内容");
            sb.AppendLine("红字最小像素=" + VICTIM_MIN_PX + "          # 红字太少的一行不参与判断");
            sb.AppendLine("死亡判红字最小=" + deathRedMin + "        # 死亡判定：这一行【左半】至少要有这么多红字像素（敌人的名字）才算我被打死（默认 100）");
            sb.AppendLine("死亡判右金最小=" + deathRightGoldMin + "        # 死亡判定：这一行【右半】至少要有这么多金色像素（你的名字）才算我被打死（默认 60）");
            sb.AppendLine("# ===== v7.0 阵亡回放死亡判定（仅多人模式）：被击杀后左上角出现「阵亡回放」白色大字 → 判定你死了 =====");
            sb.AppendLine("# 这是比击杀栏更直接的死亡证据：模板笔画匹配只看字形、不看背景（雾天/白云不会误判）。");
            sb.AppendLine("# 判定后走老一套：停三杀BGM、停终极技能音频、人头清零。使命战场模式不参与。");
            sb.AppendLine("阵亡回放死亡判定=" + (deathReplayEnabled ? "1" : "0"));
            sb.AppendLine("阵亡回放模板=" + deathReplayTemplateFile);
            sb.AppendLine("阵亡回放X=" + deathReplayX);
            sb.AppendLine("阵亡回放Y=" + deathReplayY);
            sb.AppendLine("阵亡回放宽=" + deathReplayW);
            sb.AppendLine("阵亡回放高=" + deathReplayH);
            sb.AppendLine("阵亡回放匹配阈值=" + DEATH_REPLAY_MIN.ToString("0.00") + "        # 标题笔画命中率阈值（不触发就调低如0.60，误判就调高）");
            sb.AppendLine("阵亡回放确认次数=" + DEATH_REPLAY_CONFIRM + "        # 连续扫到几次才算（防一闪而过）");
            sb.AppendLine("阵亡回放最小间隔毫秒=" + DEATH_REPLAY_GAP);
            sb.AppendLine("阵亡回放扫描毫秒=" + DEATH_REPLAY_SCAN_MS + "        # 扫描节拍（回放是秒级事件，200 足够；越小越费CPU）");
            sb.AppendLine("击杀栏死亡判定=" + (killbarDeathEnabled ? "1" : "0") + "        # 旧的击杀栏死亡推断(v6.9.4)，默认关；想两层保险就改 1");
            sb.AppendLine("# ===== 开局倒计时 BGM（部署倒数 1 出现后等 1.5 秒）=====");
            sb.AppendLine("图标2提示=" + (icon2Enabled ? "1" : "0"));
            sb.AppendLine("图标2音乐=" + icon2Sound);
            sb.AppendLine("图标2最小间隔毫秒=" + ICON2_MIN_GAP_MS);
            sb.AppendLine("# ===== v5.6 三杀 BGM（只多人模式）：一条命里 N 秒内拿到 3 杀 → 开始播这首音乐 =====");
            sb.AppendLine("# 音乐文件留空 = 不播（达成三杀时只在日志里提示）。支持 mp3/wav/m4a 等（用 WPF 播放器）");
            sb.AppendLine("三杀音乐=" + bgmPath);
            sb.AppendLine("三杀音乐音量=" + bgmVol);
            sb.AppendLine("三杀音乐启用=" + (bgmEnabled ? "1" : "0"));
            sb.AppendLine("三杀音乐循环=" + (bgmLoop ? "1" : "0"));
            sb.AppendLine("三杀判定秒数=" + bgmWindowSec);
            sb.AppendLine("三杀需击杀数=" + bgmNeedKills);
            sb.AppendLine("三杀暂停仍自动播=" + (bgmPauseAutoStart ? "1" : "0") + "        # 1 = 手动暂停只是停当前这首歌，三杀达成照样自动重新开播；0 = 暂停期间三杀不响（老行为）");
            sb.AppendLine("# ===== 预留功能位（还没做，先占个位置；以后要加的功能写在这里）=====");
            sb.AppendLine("预留1=" + ph1);
            sb.AppendLine("预留2=" + ph2);
            sb.AppendLine("预留3=" + ph3);
            sb.AppendLine("# ===== v6.0 终极技能（多人模式专属）：一条命里放技能就播你自己的台词+背景音乐 =====");
            sb.AppendLine("# 原理：在【充能满格】时点一次界面上的【标定满格】，在【用完/空】时点一次【标定空】，");
            sb.AppendLine("#       程序把这两张图存到 终极技能模板 文件夹，之后用「当前画面在这两者之间的位置」算出充能%；");
            sb.AppendLine("#       满格后一旦开始掉 = 技能开始放 → 播台词+背景音乐；掉到接近空 = 技能结束 → 音乐停止。");
            sb.AppendLine("# 每个技能两条音频：台词（一句就结束）/ 音乐（循环到技能结束），两路独立，互不干扰。");
            sb.AppendLine("终极技能_启用=" + (ultEnabled ? "1" : "0"));
            sb.AppendLine("# ★ 用哪个键当【释放终极技能】的触发键：默认 X。只有用按键触发时才听这个键。");
            sb.AppendLine("终极技能_用按键触发=" + (ultUseKeyTrigger ? "1" : "0") + "        # 0 = 不听键盘，只用画面变化判断（不推荐）");
            sb.AppendLine("终极技能_按键=" + ((Keys)ultKeyVk).ToString() + "               # 游戏里的释放键，写 X 或 A~Z、0~9、F1~F12，也可以写键码数字（X=88）");
            sb.AppendLine("终极技能_调试提示音=" + (ultDebugBeep ? "1" : "0") + "        # 1 = 每收到一次按键就响一声（局内用它确认按键到底有没有被听到）");
            sb.AppendLine("终极技能_走光比例=" + ultRingKeepRatio.ToString("0.00") + "          # 框里【亮点像素】掉到开播时的这个比例以下 = 能量走光 → 停音乐（默认 0.30）");
            sb.AppendLine("终极技能_走光亮度降幅=" + ultLumDropMin.ToString("0.00") + "        # 框内亮度至少掉这么多、并且不再下降 = 能量走光 → 停音乐（默认 0.18）");
            sb.AppendLine("省屏阈值毫秒=" + capSlowThrMs.ToString("0") + "              # 抓屏平均耗时超过它就进入【省屏模式】让路给红叉（录屏时用；默认 12）");
            sb.AppendLine("终极技能_图标在场阈值=" + ultIconPresentThr.ToString("0.00") + "        # 与任一参考图差异 ≤ 这个值就算【图标还在】（开镜会让图标消失；默认 0.45）");
            sb.AppendLine("终极技能_结束停台词=" + ultStopVoiceOnEnd + "          # 1 = 技能结束时台词也一起停（默认）；0 = 让台词自己放完");
            sb.AppendLine("终极技能_当前=" + ultSkillIndex + "            # 现在用的是第几个技能（1~" + ULT_MAX + "）");
            sb.AppendLine("# 检测框：终极技能图标（那个圆环条）所在的小方块；默认按 2560x1440 实测校准");
            sb.AppendLine("终极技能_框X=" + ultX);
            sb.AppendLine("终极技能_框Y=" + ultY);
            sb.AppendLine("终极技能_框宽=" + ultW);
            sb.AppendLine("终极技能_框高=" + ultH);
            sb.AppendLine("# 检测节拍(ms)：终极技能是「几秒级」的事件，100ms 足够快（越小越费CPU）");
            sb.AppendLine("终极技能_采样毫秒=" + ultSampleMs);
            sb.AppendLine("终极技能_确认帧数=" + ultConfirm + "            # 连续几帧达标才算（防抖）");
            sb.AppendLine("终极技能_满格阈值=" + ultFullThr.ToString("0.00") + "          # 充能≥这个值 = 满格待放");
            sb.AppendLine("终极技能_结束阈值=" + ultEndThr.ToString("0.00") + "          # 充能≤这个值 = 技能结束");
            sb.AppendLine("终极技能_开始判定幅度=" + ultDropThr.ToString("0.00") + "        # 从满格掉这么多 = 开始释放");
            sb.AppendLine("终极技能_稳定容差=" + ultStableTol.ToString("0.00") + "          # 满格待命要求读数波动不超过这个值（防乱跳误触发）");
            sb.AppendLine("终极技能_满格差异上限=" + ultDiffFullThr.ToString("0.00") + "        # 和满格图【变化像素比例】≤这个值 = 判为满格（默认 0.06；调大=更容易算满格）");
            sb.AppendLine("终极技能_开始变化下限=" + ultDiffMoveThr.ToString("0.00") + "        # 满格后差异≥这个值 = 条开始动了 → 播放（默认 0.25）");
            sb.AppendLine("终极技能_空差异上限=" + ultDiffEmptyThr.ToString("0.00") + "          # 和空图【变化像素比例】≤这个值 = 没能量了 → 停音乐（默认 0.03）");
            sb.AppendLine("终极技能_单帧最大变化=" + ultJumpTol.ToString("0.00") + "        # 一帧最多允许变化多少；只有平滑地往下掉才认成【开始释放】");
            sb.AppendLine("终极技能_最大持续秒数=" + (ultMaxRunMs / 1000) + "        # 兜底：超过这么久没判到结束就强停音乐");
            sb.AppendLine();
            sb.AppendLine("# ===== 27 个终极技能各自的音频（想用哪个就把它的三条填上）=====");
            sb.AppendLine("#   终极技能N_名称    = 备注名（随便写，方便自己认）");
            sb.AppendLine("#   终极技能N_台词    = 台词音频路径（放技能时播一次，播完就结束）");
            sb.AppendLine("#                        ★ v7.1 可以配【多条】：用竖线 | 隔开，例如 D:\\a.mp3|D:\\b.mp3|D:\\c.mp3");
            sb.AppendLine("#   终极技能N_台词模式 = 固定 / 随机 / 顺序（多条台词时播哪一条；默认固定）");
            sb.AppendLine("#   终极技能N_台词选第几条 = 固定模式播第几条（1 起）");
            sb.AppendLine("#   终极技能N_音乐    = 背景音乐路径（放技能时开始，循环播到技能结束）");
            sb.AppendLine("#   终极技能N_启用    = 1/0（0 = 这个技能不响应，先不填也行）");
            for (int uk = 1; uk <= ULT_MAX; uk++)
            {
                string tag = "终极技能" + uk + "_";
                sb.AppendLine(tag + "名称=" + ultName[uk]);
                sb.AppendLine(tag + "台词=" + ultVoice[uk]);
                sb.AppendLine(tag + "台词模式=" + (ultVoiceMode[uk] == 1 ? "随机" : (ultVoiceMode[uk] == 2 ? "顺序" : "固定")) + "        # 多条台词时播哪一条：固定 / 随机 / 顺序");
                sb.AppendLine(tag + "台词选第几条=" + Math.Max(1, ultVoicePick[uk]) + "        # 固定模式播第几条（1 起）");
                sb.AppendLine(tag + "台词音量=" + ultVoiceVol[uk]);
                sb.AppendLine(tag + "音乐=" + ultMusic[uk]);
                sb.AppendLine(tag + "音乐音量=" + ultMusicVol[uk]);
                sb.AppendLine(tag + "循环=" + ultLoop[uk]);
                sb.AppendLine(tag + "启用=" + ultUse[uk]);
            }
            AtomicConfigWrite(sb.ToString());
            try { cfgWriteTime = File.GetLastWriteTimeUtc(cfgPath); cfgWriteLen = new FileInfo(cfgPath).Length; } catch { }
        
}
        
catch { 
}
    
}



    /* ==================== 外部改 config.ini → 自动重新载入并立即生效 ==================== */
    /* 重载/切换模式后清掉检测记忆，避免用旧的"金色行数"误触发一次 */

    void ResetDetectionState()
    {
        System.Threading.Interlocked.Exchange(ref battleResetRequested,1);

        ResetMpRuntime();
        iconPresent = false; lastIconSeenFast = 0; lastIconSeenFull = 0; iconAbsentLogged = false;
        slotGold[0] = slotGold[1] = slotGold[2] = false;
        goldSlotsPrev = 0; patPrev = 0;
    }


    /* ★ v5.5 红叉独立快节拍：原来红叉和击杀栏挤在同一个 timer 里，
     * 两个通道都要抓屏 → 一帧要 15~20ms → 红叉的响应被击杀栏拖慢。
     * 现在红叉自己一个 timer（默认 8ms），互不干扰。 */
    System.Threading.Thread markThread;
    volatile bool markThreadRun = false;

    /* ★ v5.6：界面那一侧的节拍 = 检测线程的节拍（界面只负责"消费新帧"）
     * "采样间隔毫秒" 现在只用来折算"若干毫秒 ≈ 几帧"，不再决定抓屏快慢 */
    void ApplyTickInterval()
    {
        try { if (timer != null) timer.Interval = Math.Max(3, MARK_SAMPLE_MS); } catch { }
    }

    /* ==================== ★ v6.8.2 监听"释放终极技能"那个键（你说的 X）====================
     * 你的反馈："只有在助手界面按 X 才生效，游戏里按没用"，而且游戏是 2K 独占全屏。
     * 原因：独占全屏的游戏 + 反外挂，会让别的程序"轮询键盘状态"（GetAsyncKeyState）读不到按键 ——
     *       只有本程序窗口在前台时才读得到。所以现在同时开三条通道，谁先收到算谁的，并在日志注明是哪条：
     *   ① Raw Input（RIDEV_INPUTSINK）—— 最可靠的"后台听键盘"方式，全屏游戏里也照样收到（Win7+）
     *   ② 低级键盘钩子 WH_KEYBOARD_LL —— 关键是要装在【界面线程】上（它有消息循环）：
     *      以前装在后台线程上又没有消息循环，所以它一个事件都收不到（这就是当时"钩子不生效"的原因）
     *   ③ GetAsyncKeyState 轮询 —— 兜底（前台时有效）
     * 三条都只是"听"：不注入、不模拟按键、不读写游戏内存、不改游戏文件。
     * 不想要这个功能：config.ini 里 终极技能_用按键触发=0 */
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    static extern IntPtr GetModuleHandle(string lpModuleName);
    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    static IntPtr ultKbHook = IntPtr.Zero;
    static LowLevelKeyboardProc ultKbProc;              // 必须保持引用，否则会被 GC 回收
    static int ultKeyVk = 0x58;                          // 默认监听 X（0x58）
    static readonly System.Diagnostics.Stopwatch ultKeySw = new System.Diagnostics.Stopwatch();   // ★ v7.2 量"按键→出声"的真实延迟

    /* ★ v6.8.4 所有按键事件都先经过这里（Raw Input 和键盘钩子两条通道都会调它）。
     *   为什么要自己识别组合键：游戏里连系统的 RegisterHotKey 都可能收不到（和 X 键一个道理），
     *   所以 Ctrl+Alt+F1/F2/F3/F4、Ctrl+Shift+1/2/3/4 这些"局内要用的"组合键，
     *   现在由我们自己在这条通道上识别 —— 游戏在前台也能按（暂停不生效就是这么修掉的）。
     *   系统热键那边也会触发同样的动作，所以 DoHotkeyAction 里有 500ms 去重。 */
    static bool kCtrl = false, kAlt = false, kShift = false;
    static KillSoundApp appInst;                          // 给静态的钩子回调访问实例（单实例程序，安全）

    static void OnKeyEventRaw(ushort vk, bool down)
    {
        try
        {
            // 修饰键状态自己维护
            if (vk == 0x11 || vk == 0xA2 || vk == 0xA3) { kCtrl = down; return; }
            if (vk == 0x12 || vk == 0xA4 || vk == 0xA5) { kAlt = down; return; }
            if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) { kShift = down; return; }
            if(vk==ultKeyVk)
            {
                if(appInst!=null)appInst.AcceptUltNativeKey(down,"Raw Input");
                return;
            }
            if(!down)return;
            // ② 局内要用的组合键（Ctrl+Alt+… / Ctrl+Shift+…）
            string act = null;
            if (kCtrl && kAlt)
            {
                if (vk == 0x70) act = "calibfull";        // F1
                else if (vk == 0x71) act = "calibempty";  // F2
                else if (vk == 0x72) act = "pause";       // F3
                else if (vk == 0x73) act = "shot";        // F4
                else if (vk == 0x51) act = "toggle";      // Q
                else if (vk == 0x57) act = "box";         // W
                else if (vk == 0x49) act = "nudgetarget"; // I  ★ v7.6 切换微调目标
                else if (vk == 0x53) act = "calibshot";   // S  ★ v7.6 拍一张带框的画面
                else if (vk == 0x52) act = "progressreset";
                else if (vk == 0x41) act = "autoalign";   // A  ★ v7.9 自动对齐击杀栏框
                else if (vk == 0x26) act = kShift ? "nudge_h+" : "nudge_up";      // ↑ / Ctrl+Alt+Shift+↑ 改高
                else if (vk == 0x28) act = kShift ? "nudge_h-" : "nudge_down";    // ↓
                else if (vk == 0x25) act = "nudge_left";  // ←
                else if (vk == 0x27) act = "nudge_right"; // →
                else if (vk == 0xDB) act = "nudge_w-";    // [
                else if (vk == 0xDD) act = "nudge_w+";    // ]
                else if (vk == 0x68) act = "nudge_up";    // 小键盘 8
                else if (vk == 0x62) act = "nudge_down";  // 小键盘 2
                else if (vk == 0x64) act = "nudge_left";  // 小键盘 4
                else if (vk == 0x66) act = "nudge_right"; // 小键盘 6
                else if (vk == 0x69) act = "nudge_h+";    // 小键盘 9
                else if (vk == 0x63) act = "nudge_h-";    // 小键盘 3
                else if (vk == 0x67) act = "nudge_w-";    // 小键盘 7
                else if (vk == 0x61) act = "nudge_w+";    // 小键盘 1
            }
            else if (kCtrl && kShift)
            {
                if (vk == 0x31) act = "calibfull";        // 1
                else if (vk == 0x32) act = "calibempty";  // 2
                else if (vk == 0x33) act = "pause";       // 3
                else if (vk == 0x34) act = "shot";        // 4
            }
            if (act != null) DoHotkeyAction(act, "按键通道");
        }
        catch { }
    }




    /* 执行一个"局内快捷键"动作（带 500ms 去重：系统热键和按键通道各触发一次也只算一次） */
    static string hkLast = ""; static int hkLastAt = 0;
    static void DoHotkeyAction(string act, string from)
    {
        int nowT = Environment.TickCount;
        int hkWin = (act != null && act.StartsWith("nudge")) ? 60 : 500;   // ★ v7.6 微调要能连点
        if (act == hkLast && nowT - hkLastAt < hkWin) return;
        hkLast = act; hkLastAt = nowT;
        try
        {
            if (appInst == null) return;
            if (appInst.InvokeRequired) { appInst.BeginInvoke((MethodInvoker)delegate { appInst.RunHotkeyAction(act, from); }); return; }
            appInst.RunHotkeyAction(act, from);
        }
        catch { }
    }

    void RunHotkeyAction(string act, string from)
    {
        try
        {
            switch (act)
            {
                case "progressreset": ManualResetMpProgress(from); break;
                case "pause": SetUltSuspended(!ultSuspended); break;
                case "calibfull": Log("（" + from + " 触发：标定满格）"); UltCalibrate(true, false); break;
                case "calibempty": Log("（" + from + " 触发：标定空）"); UltCalibrate(false, false); break;
                case "shot": SaveUltShot("快捷键"); break;
                case "toggle": ToggleEnabled(null, null); break;
                case "box": ToggleBox(); break;
                case "calibshot": SaveCalibShot(from); break;
                // ★ v7.6 方向键微调（游戏里也能用：按键通道收到 Ctrl+Alt+方向键就走这里）
                case "nudge_up": NudgeCalib(-2, 0, 0, 0, from); break;
                case "nudge_down": NudgeCalib(2, 0, 0, 0, from); break;
                case "nudge_left": NudgeCalib(0, -8, 0, 0, from); break;
                case "nudge_right": NudgeCalib(0, 8, 0, 0, from); break;
                case "nudge_h+": NudgeCalib(0, 0, 2, 0, from); break;
                case "nudge_h-": NudgeCalib(0, 0, -2, 0, from); break;
                case "nudge_w+": NudgeCalib(0, 0, 0, 2, from); break;
                case "nudge_w-": NudgeCalib(0, 0, 0, -2, from); break;
                case "nudgetarget": ToggleNudgeTarget(); break;
                case "autoalign": AutoAlignFeedBox(from); break;
            }
        }
        catch (Exception ex) { Log("⚠ 快捷键动作失败(" + act + "): " + ex.Message); }
    }

    /* ---- Raw Input ---- */
    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE { public ushort usUsagePage; public ushort usUsage; public int dwFlags; public IntPtr hwndTarget; }
    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER { public int dwType; public int dwSize; public IntPtr hDevice; public IntPtr wParam; }
    [StructLayout(LayoutKind.Sequential)]
    struct RAWKEYBOARD { public ushort MakeCode; public ushort Flags; public ushort Reserved; public ushort VKey; public uint Message; public uint ExtraInformation; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
    const int WM_INPUT = 0x00FF;
    const uint RID_INPUT = 0x10000003;
    const int RIM_TYPEKEYBOARD = 1;
    const int RIDEV_INPUTSINK = 0x00000100;             // 窗口不在前台也收（这条是关键）

    static volatile bool ultKeyHitRaw = false, ultKeyHitHook = false;   // ① ② 两条通道的"收到按下"标志
    static int ultKeyRawAll = 0, ultKeyRawHit = 0, ultKeyHookAll = 0, ultKeyHookHit = 0, ultKeyPollHit = 0;
    static int ultRawMsgs = 0, ultRawParseFail = 0, ultRawNotKb = 0;
    static bool rawExtLogged = false;   // ★ v7.7 扩展键换算成功只写一次日志   // 诊断用：WM_INPUT 到了几条、解析失败几次、非键盘几条
    string ultKeyChannel = "?";                          // 最近一次是从哪条通道听到的
    static bool ultKeyRawLogged = false, ultKeyHookLogged = false;
    bool ultUseKeyTrigger = true;                        // 是否用按键触发（可配置关闭）
    bool ultDebugBeep = false;                           // ★ v6.8.3 调试音：收到按键就"嘀"一声（游戏里用耳朵验证按键有没有被听到）
    /* ★ v6.8.3 是不是以管理员身份在跑。
     *   为什么重要（你反馈的"游戏里按 X 没反应、只有助手界面里管用"）：
     *   带反外挂的游戏基本都是【以管理员身份】启动的。Windows 从 Vista 起有一条安全限制：
     *   当前台窗口属于更高权限的进程时，低权限进程的键盘钩子/读取会被系统直接拦掉（防止键盘记录器偷管理员程序的按键）。
     *   所以普通权限运行的本程序，只有在游戏切出去（本程序在前台）时才收得到按键 —— 和你的现象完全一致。 */
    static bool IsElevated()
    {
        try
        {
            using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /* 用管理员身份把自己重启一遍（界面上有按钮，托盘菜单里也有） */
    void RestartAsAdmin()
    {
        try
        {
            if (IsElevated()) { Log("（已经是管理员权限了，不用重启）"); ShowToast("已经是管理员权限"); return; }
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = System.Reflection.Assembly.GetExecutingAssembly().Location;
            psi.Arguments = "--adminrestart";
            psi.UseShellExecute = true;
            psi.Verb = "runas";                  // 这一句会弹 UAC 确认框
            Log("正在以【管理员身份】重新启动本程序（请在弹框里点【是】）……");
            FlushLog();
            System.Diagnostics.Process.Start(psi);
            System.Threading.Thread.Sleep(400);
            try { if (tray != null) tray.Visible = false; } catch { }
            Environment.Exit(0);                 // 旧实例让位，新实例（管理员）接管
        }
        catch (Exception ex)
        {
            Log("⚠ 以管理员身份重启失败（多半是你在 UAC 弹框里点了【否】）: " + ex.Message);
            Log("   也可以手动来：关掉本程序 → 右键 击杀音效助手.exe → 以管理员身份运行");
            FlushLog();
            ShowToast("⚠ 管理员重启被取消（你也可以右键exe→以管理员身份运行）");
        }
    }

    /* 记录"这次是从哪条通道听到按键的"，并把"通道统计"写进日志 */
    int ultKeyStatAt = 0;

    /* ★ v6.8.2 把 config 里的按键名解析成虚拟键码：支持 X 这样的单个字母、0-9、F1~F12，
     *   也可以直接写数字（例如 88 就是 X）。解析不出来就返回 0（保持原来的键不变）。 */
    int ParseKeyName(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        s = s.Trim();
        int num;
        if (int.TryParse(s, out num) && num > 0 && num < 256) return num;
        string u = s.ToUpper();
        if (u.Length == 1)
        {
            char c = u[0];
            if (c >= 'A' && c <= 'Z') return (int)Keys.A + (c - 'A');
            if (c >= '0' && c <= '9') return (int)Keys.D0 + (c - '0');
        }
        if (u.Length >= 2 && u[0] == 'F')
        {
            int fn;
            if (int.TryParse(u.Substring(1), out fn) && fn >= 1 && fn <= 12) return (int)Keys.F1 + (fn - 1);
        }
        if (u == "SPACE" || u == "空格") return (int)Keys.Space;
        if (u == "TAB") return (int)Keys.Tab;
        if (u == "SHIFT") return (int)Keys.ShiftKey;
        if (u == "CTRL" || u == "CONTROL") return (int)Keys.ControlKey;
        if (u == "ALT") return (int)Keys.Menu;
        return 0;
    }

    void InstallUltKeyHook()
    {
        try
        {
            if (!ultUseKeyTrigger) { Log("（终极技能：按键触发已关闭，只用画面变化判断）"); return; }
            if (IsHandleCreated) RegisterRawKeyboard(Handle);
            bool elev = IsElevated();
            if (elev)
                Log("✔ 权限检查：本程序正在以【管理员权限】运行 —— 这样在独占全屏 / 带反外挂的游戏里也能收到键盘（这是关键）");
            else
            {
                Log("⚠ 权限检查：本程序【不是】管理员权限 —— 如果你的游戏是以管理员身份启动的（带反外挂的游戏基本都是），"
                    + "Windows 会拦住键盘事件，于是【你在游戏里按 X 程序收不到，只有把游戏切出去、本程序在前台时才收得到】。");
                Log("   解决办法（任选一个）：① 关掉本程序 → 右键 击杀音效助手.exe →【以管理员身份运行】；"
                    + "② 点第②页的【🛡 以管理员身份重启】按钮；③ 托盘右键菜单里也有这一项。");
            }
            Log("✔ 按键监听已启用：释放键 = " + ((Keys)ultKeyVk).ToString()
                + "（三条通道一起听：Raw Input / 键盘钩子 / 状态查询；都只是【听】，不注入、不模拟、不读写游戏内存）");
            Log("   如果不想要这个功能：config.ini 里 终极技能_用按键触发=0");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 按键监听初始化异常: " + ex.Message); }
    }

    /* ① 注册 Raw Input：usUsagePage=1/Usage=6 就是键盘；RIDEV_INPUTSINK = 窗口不在前台也收 */
    void RegisterRawKeyboard(IntPtr hwnd)
    {
        try
        {
            RAWINPUTDEVICE[] rid = new RAWINPUTDEVICE[1];
            rid[0].usUsagePage = 0x01; rid[0].usUsage = 0x06;
            rid[0].dwFlags = RIDEV_INPUTSINK; rid[0].hwndTarget = hwnd;
            bool ok = RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
            if (ok) Log("✔ 按键通道①：Raw Input 已注册（这条在独占全屏游戏里也能收到键盘）");
            else Log("⚠ 按键通道① Raw Input 注册失败（错误码 " + Marshal.GetLastWin32Error() + "），还有勾子和查询两条通道");
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ Raw Input 注册异常: " + ex.Message); }
    }

    /* 收到一条 Raw Input 键盘消息 */
    void HandleRawInputMessage(IntPtr lParam)
    {
        ultRawMsgs++;
        try
        {
            uint size = 0;
            uint hdr = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, hdr);
            if (size == 0 || size > 1024) { ultRawParseFail++; return; }
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(lParam, RID_INPUT, buf, ref size, hdr) != size) { ultRawParseFail++; return; }
                // 头部 dwType（前 4 字节）先看一眼类型
                if (Marshal.ReadInt32(buf) != RIM_TYPEKEYBOARD) { ultRawNotKb++; return; }
                // ★ v6.8.2 偏移必须按 RAWINPUTHEADER 的真实大小算：
                //   x64 上头部是 24 字节（dwType4+dwSize4+hDevice8+wParam8），不是 8 ——
                //   之前按 8 字节取，读到的"VKey"是 hDevice 的字节，所以永远命中 0。
                long baseOff = Marshal.SizeOf(typeof(RAWINPUTHEADER));
                IntPtr k = (IntPtr)((long)buf + baseOff);
                ushort flags = (ushort)Marshal.ReadInt16(k, 2);      // RAWKEYBOARD: MakeCode(+0) Flags(+2)
                ushort make = (ushort)Marshal.ReadInt16(k, 0);       // RAWKEYBOARD: MakeCode(+0)
                ushort vk = (ushort)Marshal.ReadInt16(k, 6);         // Reserved(+4) VKey(+6)
                /* ★ v7.7 【关键修复】方向键 / 小键盘 这类"扩展键"，Raw Input 给的 VKey 常常是 0xFF，
                   直接拿它去比对就永远对不上 —— 于是"桌面上按 Ctrl+Alt+方向键 能推框（走系统热键），
                   游戏里按却完全没反应（只剩 Raw Input 这条路）"。这里按标准做法用扫描码换算：
                   带 RI_KEY_E0(0x02) 的键补上 0xE000 前缀，再用 MapVirtualKey(...,MAPVK_VSC_TO_VK_EX)。 */
                if (vk == 0xFF || vk == 0)
                {
                    uint sc = make;
                    if ((flags & 0x02) != 0) sc |= 0xE000;          // RI_KEY_E0 = 扩展键
                    uint m = MapVirtualKey(sc, 3);                  // 3 = MAPVK_VSC_TO_VK_EX
                    if (m != 0)
                    {
                        vk = (ushort)m;
                        if (!rawExtLogged)
                        {
                            rawExtLogged = true;
                            Log("✔ 按键通道①：扩展键（方向键/小键盘）已能正确识别（Raw Input 给的是 0xFF，已用扫描码换算 → VK " + vk + "）");
                            FlushLog();
                        }
                    }
                }
                ultKeyRawAll++;
                bool isBreak = (flags & 0x01) != 0;        // RI_KEY_BREAK = 松开
                OnKeyEventRaw(vk, !isBreak);               // ★ v6.8.4 统一入口：释放键 + 局内组合键都在这
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
    }

    /* ② 低级键盘钩子：装在【独立的消息线程】上。
     *   ★ 两个必须注意的点（都踩过）：
     *     ① 钩子回调是在"安装它的那个线程"上被调用的，所以那个线程必须有消息循环 ——
     *        以前装在后台线程又没有消息循环，于是一个事件都收不到；
     *     ② 也不能装在界面线程上：界面一忙（刷新状态文字、抓检测框预览图），
     *        系统会认为钩子"超时"，直接把这次按键跳过（Windows 的 LowLevelHooksTimeout）。
     *        装在这个只跑消息循环的干净线程上，才不会漏键。 */
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }
    [DllImport("user32.dll")] static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG lpMsg);

    void InstallKeyboardHookOnUiThread()
    {
        try
        {
            if (!ultUseKeyTrigger || ultKbHook != IntPtr.Zero) return;
            System.Threading.Thread t = new System.Threading.Thread(delegate ()
            {
                try
                {
                    ultKbProc = new LowLevelKeyboardProc(UltKbHookProc);
                    ultKbHook = SetWindowsHookEx(WH_KEYBOARD_LL, ultKbProc, GetModuleHandle(null), 0);
                    if (ultKbHook == IntPtr.Zero)
                    {
                        Log("⚠ 按键通道② 键盘钩子安装失败（错误码 " + Marshal.GetLastWin32Error() + "），还有 Raw Input 和查询两条通道");
                        FlushLog();
                        return;
                    }
                    Log("✔ 按键通道②：低级键盘钩子已装在【独立消息线程】上（不会因为界面忙而被系统跳过）");
                    FlushLog();
                    MSG msg;
                    while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
                }
                catch (Exception ex) { Log("⚠ 按键钩子线程异常: " + ex.Message); }
            });
            t.IsBackground = true;
            t.Name = "按键钩子";
            t.Start();
        }
        catch (Exception ex) { Log("⚠ 键盘钩子安装异常: " + ex.Message); }
    }

    static IntPtr UltKbHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                int vk = Marshal.ReadInt32(lParam);
                ultKeyHookAll++;
                bool down = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
                if(vk==ultKeyVk){if(appInst!=null)appInst.AcceptUltNativeKey(down,"键盘钩子");}else OnKeyEventRaw((ushort)vk,down);          // ★ v6.8.4 统一入口（含修饰键跟踪和组合键）
                if(down && vk==ultKeyVk)ultKeyHookHit++;
            }
        }
        catch { }
        return CallNextHookEx(ultKbHook, nCode, wParam, lParam);
    }



    void RemoveUltKeyHook()
    {
        try { if (ultKbHook != IntPtr.Zero) { UnhookWindowsHookEx(ultKbHook); ultKbHook = IntPtr.Zero; } } catch { }
    }

    /* 取一次"刚按了释放键"的标志（取完清掉） */
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

    /* 取一次"刚按了释放键"的标志（取完清掉）。
     * ★ v6.8.2 三条通道按优先级取：① Raw Input ② 键盘钩子 ③ GetAsyncKeyState 查询（兜底）。
     *   为什么改：你说"只有在助手界面按 X 才生效" —— 独占全屏游戏里"查询法"读不到按键，
     *   必须靠 Raw Input / 键盘钩子。三条都只是"听"，不注入、不模拟、不读写游戏内存。 */

    bool ConsumeUltKey()
    {
        PollUltReleaseKey();
        if(!UltKeyboardAllowed()){ultInput.Cancel();return false;}
        int at;string source;
        if(!ultInput.Take(Environment.TickCount,out at,out source))return false;
        System.Threading.Interlocked.Increment(ref ultConsumed);
        ultAcceptedKeyAt=ultKeyLastAt=at;ultKeyChannel=source;return true;
    }




    /* ★ v6.8.3 连拍取证：每秒 5 张检测框画面 + 同时写一份数据（每帧的红条像素/亮度/与参考差异）。
     *   用法：在界面点按钮 → 切进游戏 → 按一次 X（放技能）→ 等技能结束 → 回来把文件夹发我。
     *   目的：万一游戏里连快捷键都收不到，也能拿到"按键前后"的真实画面，把判定阈值调准。 */
    volatile bool ultBurstStop = false;
    void StartUltBurst()
    {
        try
        {
            if (ultBurstStop) { Log("（连拍正在进行中，等它自己结束或重启程序）"); return; }
            ultBurstStop = false;
            string dir = Path.Combine(outDir, "连拍_" + DateTime.Now.ToString("HHmmss"));
            Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, "连拍数据.txt");
            Log("📸 连拍开始：正在把检测框里的画面每秒 5 张存到 " + dir);
            Log("   请现在切进游戏，按一次 X 放技能、等技能结束，再回来把整个文件夹发我。");
            FlushLog();
            System.Threading.Thread t = new System.Threading.Thread(delegate ()
            {
                try
                {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("时间\t帧号\t红条像素\t平均亮度\t与满格差异\t与空图差异\t画面变化%\t状态");
                    int n = 0;
                    int t0 = Environment.TickCount;
                    while (!ultBurstStop && n < 200 && Environment.TickCount - t0 < 40000)
                    {
                        try
                        {
                            byte[] px = ultLatestPx;
                            if (px != null)
                            {
                                int warm = WarmPixels(px);
                                int m = px.Length / 3; double s1 = 0;
                                for (int i = 0; i < m; i++) s1 += 0.299 * px[i * 3] + 0.587 * px[i * 3 + 1] + 0.114 * px[i * 3 + 2];
                                double lum = s1 / Math.Max(1, m);
                                    if (saveDebugImgs)
                                        using (Bitmap b = PxToBitmap(px))
                                            b.Save(Path.Combine(dir, "f" + n.ToString("000") + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                                sb.AppendLine(DateTime.Now.ToString("HH:mm:ss.fff") + "\t" + n + "\t" + warm + "\t" + lum.ToString("0.0")
                                    + "\t" + (ultDiffFullMask < 0 ? "?" : (ultDiffFullMask * 100).ToString("0") + "%")
                                    + "\t" + (ultDiffEmptyMask < 0 ? "?" : (ultDiffEmptyMask * 100).ToString("0") + "%")
                                    + "\t" + ultFrameMovePct.ToString("0.00") + "%"
                                    + "\t" + (ultRunning ? "释放中" : ultArmed ? "满格待命" : "空闲"));
                                try { File.WriteAllText(csv, sb.ToString(), new UTF8Encoding(false)); } catch { }
                                n++;
                            }
                        }
                        catch { }
                        System.Threading.Thread.Sleep(200);
                    }
                    Log("📸 连拍结束：共 " + n + " 张 → " + dir);
                    FlushLog();
                    ShowToast("📸 连拍完成（" + n + " 张），把 输出 里的连拍文件夹发我");
                }
                catch (Exception ex) { Log("⚠ 连拍异常: " + ex.Message); }
                finally { ultBurstStop = false; }
            });
            t.IsBackground = true;
            t.Name = "连拍取证";
            t.Start();
        }
        catch (Exception ex) { Log("⚠ 连拍启动失败: " + ex.Message); }
    }

    /* 三条通道的"收到多少键事件 / 命中多少次"—— 每 60 秒写一行日志，
     * 这样一眼就能看出"游戏里到底哪条通道在工作、有没有收到键盘" */
    void LogUltKeyChannelStats(int now)
    {
        if (now - ultKeyStatAt < 60000) return;
        ultKeyStatAt = now;
        Log("⌨ 按键通道统计（每 60 秒一行）：Raw Input 收到 " + ultKeyRawAll + " 个键事件 / 命中 " + ultKeyRawHit
            + "（WM_INPUT 共 " + ultRawMsgs + " 条，解析失败 " + ultRawParseFail + "，非键盘 " + ultRawNotKb + "）"
            + "   ｜ 键盘钩子 收到 " + ultKeyHookAll + " / 命中 " + ultKeyHookHit
            + "   ｜ 状态查询 命中 " + ultKeyPollHit + "   最近一次来源=" + ultKeyChannel);
    }

    /* ★ v5.5 独立快节拍线程：抓屏 + 两个通道判断都在这一个线程里跑 */
    /* ★ v6.9.1 终极技能检测：独立线程（以前和红叉共用一条线程，终极技能每次抓屏/算像素
     *   都会把红叉的采样往后推 —— 这就是红叉响应变慢的来源）。现在各跑各的，互不拖慢。
     *   另外加了"按 X 立刻唤醒"：不用等采样周期到点，按键一到就马上抓一帧判断，
     *   这样既能放宽采样间隔（少抢屏、少影响红叉），又不会让终极技能的反应变慢。 */
    System.Threading.Thread ultThread; volatile bool ultThreadRun = false;
    static readonly System.Threading.AutoResetEvent ultWake = new System.Threading.AutoResetEvent(false);
    long ultTickSum = 0; int ultTickN = 0, ultTickMax = 0, ultTickStatAt = 0;

    void StartUltTimer()
    {
        try
        {
            if (ultThread != null) return;
            ultThreadRun = true;
            ultThread = new System.Threading.Thread(delegate ()
            {
                System.Diagnostics.Stopwatch sw = new System.Diagnostics.Stopwatch();
                while (ultThreadRun)
                {
                    DrainUltInputDiagnostics();
                    sw.Restart();
                    try { if (enabled) UltTick(Environment.TickCount, false); }
                    catch (Exception uex)
                    {
                        if (Environment.TickCount - ultErrLogAt > 30000)
                        { ultErrLogAt = Environment.TickCount; Log("⚠ 终极技能检测出错（已跳过这一帧，不影响击杀功能）: " + uex.Message); }
                    }
                    int spent = (int)sw.ElapsedMilliseconds;
                    if (spent >= 0 && spent < 5000) { ultTickSum += spent; ultTickN++; if (spent > ultTickMax) ultTickMax = spent; }
                    int nowT = Environment.TickCount;
                    if (nowT - ultTickStatAt >= 60000)
                    {
                        ultTickStatAt = nowT;
                        Log("🎯 终极技能线程节拍（每 60 秒）：平均 " + (ultTickN > 0 ? ((double)ultTickSum / ultTickN).ToString("0.0") : "?") + "ms/次  最大 " + ultTickMax + "ms  目标 " + ultSampleMs + "ms（这条线程和红叉完全分开）");
                        ultTickSum = 0; ultTickN = 0; ultTickMax = 0;
                    }
                    // ★ v7.2 抓屏变慢（录屏）时自动降频让路；按 X 仍会立刻走快速通道，不受影响
                    int interval = capSlowMode ? Math.Max(300, ultSampleMs * 3) : Math.Max(1, ultSampleMs);
                    int wait = interval - spent;
                    bool woke = (wait > 0) ? ultWake.WaitOne(wait) : ultWake.WaitOne(1);
                    // ★ v7.2 被"按了 X"唤醒 → 立刻再跑一次【快速通道】：不抓屏、不等节拍，马上把音频叫起来
                    if (woke && enabled)
                    {
                        try { UltTick(Environment.TickCount, true); }
                        catch (Exception uex2)
                        {
                            if (Environment.TickCount - ultErrLogAt > 30000)
                            { ultErrLogAt = Environment.TickCount; Log("⚠ 终极技能快速通道出错: " + uex2.Message); }
                        }
                    }
                }
            });
            ultThread.IsBackground = true;
            ultThread.Name = "终极技能检测";
            ultThread.Start();
            Log("✔ 终极技能检测线程已独立启动：" + Math.Max(1, ultSampleMs) + "ms/次，按 X 会立刻唤醒（和红叉分开跑，互不拖慢）");
        }
        catch (Exception ex) { Log("⚠ 终极技能线程启动失败: " + ex.Message); }
    }


    void StartMarkerTimer()
    {
        try
        {
            if (markThread != null) return;
            markThreadRun = true;
            markThread = new System.Threading.Thread(delegate ()
            {
                System.Diagnostics.Stopwatch loopSw = System.Diagnostics.Stopwatch.StartNew();
                while (markThreadRun)
                {
                    // ★ v6.9.1 量"两轮之间实际隔了多久"（= 红叉被看到的最高频率）。
                    //   红叉的响应快慢就取决于这个间隔 + 一帧扫描，所以把它统计出来写进日志，能直接看到有没有变慢。
                    long gap = loopSw.ElapsedMilliseconds;
                    loopSw.Restart();
                    if (gap > 0 && gap < 1000) { mkGapSum += gap; mkGapN++; if (gap > mkGapMax) mkGapMax = (int)gap; }
                    // ★ v5.6：用 Stopwatch 量耗时。Environment.TickCount 的精度是 15.6ms，
                    //   量 7ms 的抓屏会读成 0，于是每轮白睡 6ms —— 白白多出 6ms 延迟
                    markSw.Restart();
                    try { if(gameMode==1) BattleTickWorker(); else if(enabled && (UseMarkerNow() || UseFeedNow())) MarkerTickWorker(); }
                    catch(Exception ex) { if(gameMode==1 && unchecked(Environment.TickCount-battleLastWarning)>3000){battleLastWarning=Environment.TickCount;Log("[战场v10] 检测异常，本轮不触发："+ex.Message);} }
                    // ★ v6.9.1 终极技能检测已经搬到【独立线程】（StartUltTimer）——
                    //   以前它和红叉共用一个线程，终极技能每次抓屏/算像素都会把红叉的采样往后推，
                    //   这就是"红叉响应变慢"的来源。现在两件事互不干扰。
                    int spent = (int)markSw.ElapsedMilliseconds;
                    int wait = (gameMode==1 ? (battleWasActive?8:40) : MARK_SAMPLE_MS) - spent;
                    if (wait > 0) System.Threading.Thread.Sleep(wait);
                    // ★ v6.9.2 抓屏变慢检测（OBS 录制时最明显）：
                    //   抓屏耗时几乎和区域大小无关（实测 120x120 与 1304x269 都是 ~15ms），
                    //   所以"只抓小块"救不了；真正的瓶颈是每次抓屏都要走系统合成通道，录屏软件一开就在这条通道上排队。
                    //   对策：一旦发现抓屏变慢，就自动让终极技能"让路"（降采样频率 + 暂停检测框预览），
                    //   把抓屏机会优先留给红叉，保证红叉响应不掉。
                    if (lastMergeMs > 0 && lastMergeMs < 5000) { capSum += lastMergeMs; capN++; if (lastMergeMs > capMax) capMax = lastMergeMs; }
                }
            });
            markThread.IsBackground = true;
            markThread.Name = "抓屏检测";
            // ★ v6.9.2 给红叉检测线程提权（AboveNormal）：录屏软件（OBS 等）会开一堆 CPU 线程抢时间片，
            //   提权后红叉这一侧优先拿到 CPU，抓屏间隔更稳、响应更稳。
            try { markThread.Priority = System.Threading.ThreadPriority.AboveNormal; } catch { }
            markThread.Start();
            Log("检测线程已启动: " + MARK_SAMPLE_MS + "ms/次（一帧只抓一次屏，红叉和击杀栏共用这一帧，谁都不拖谁）");
        }
        catch (Exception ex) { Log("⚠ 检测线程启动失败: " + ex.Message); }
    }

    /* ★ v5.6 抓屏总入口：把"红叉框 + 击杀栏框"合成一个外接矩形，一帧只抓一次
     *   （实测抓屏耗时和面积无关，都是固定 ~7ms；抓两次=14ms，抓一次=7ms，
     *     所以合成一帧既省一半时间，也避免两个线程抢 DWM 互相拖慢） */

    unsafe void CaptureShared()
    {
        mergeSw.Restart();bool wantMark=UseMarkerNow(),wantFeed=UseFeedNow();
        ScheduleMpMedalCapture(Environment.TickCount);
        Rectangle mr=MarkRect();
        sightCaptureRegion=mr;
        int feedH=slotY[Math.Max(0,slotCount-1)]+ROW_H-slotY[0]+1;
        int capW=shiftDetectEnabled?Math.Max(FEED_W,victimX+victimW-FEED_X):FEED_W;
        Rectangle fr=MpRect(FEED_X,slotY[0],capW,feedH);
        mpHudShared=false;
        if(wantFeed && CalHasFeed(0)){CalCaptureMpFeed(wantMark,mr,capW,feedH);return;}
        Rectangle union=wantMark && wantFeed?Rectangle.Union(mr,fr):wantMark?mr:fr;
        union=IncludeMpHudCapture(union,wantMark && !wantFeed);
        union=IncludeMpMedalCapture(union);
        lock(bufLock)
        {
            bool canShareMedal=mpMedalRequested && union.Contains(mpMedalRect);
            if(wantMark && !wantFeed && !canShareMedal && union==mr &&
                mr.Width==markW && mr.Height==markH)
            {
                // On marker-only frames, capture straight into the detector's
                // native-size buffer. Keep the larger shared surface cached.
                GetBuf(ref markBuf,ref markG,mr.X,mr.Y,mr.Width,mr.Height);
            }
            else if(!mpHudShared && (long)union.Width*union.Height>500000)
            {
                if(wantMark)using(Bitmap b=CaptureReference(mr,markW,markH,ref mergeBuf,ref mergeG))SetNormalizedFrame(b,ref markBuf,ref markG);
                if(wantFeed)using(Bitmap b=CaptureReference(fr,capW,feedH,ref mergeBuf,ref mergeG))SetNormalizedFrame(b,ref feedBuf,ref feedG);
            }
            else
            {
                mergeBuf=GetBuf(ref mergeBuf,ref mergeG,union.X,union.Y,union.Width,union.Height);mergeRect=union;
                mpMedalShared=canShareMedal;
                if(wantMark)CopyNormalized(mergeBuf,union,mr,markW,markH,ref markBuf,ref markG);
                if(wantFeed)CopyNormalized(mergeBuf,union,fr,capW,feedH,ref feedBuf,ref feedG);
            }
            lastMergeMs=(int)mergeSw.ElapsedMilliseconds;mergeSeqPublished=++mergeSeq;
        }
    }
    void SetNormalizedFrame(Bitmap b,ref Bitmap buffer,ref Graphics graphics)
    {
        if(graphics!=null)graphics.Dispose();if(buffer!=null)buffer.Dispose();
        buffer=(Bitmap)b.Clone();graphics=Graphics.FromImage(buffer);
    }
    void CopyNormalized(Bitmap source,Rectangle origin,Rectangle region,int w,int h,ref Bitmap buffer,ref Graphics graphics)
    {
        if(buffer==null || buffer.Width!=w || buffer.Height!=h)
        {if(graphics!=null)graphics.Dispose();if(buffer!=null)buffer.Dispose();buffer=new Bitmap(w,h,PixelFormat.Format24bppRgb);graphics=Graphics.FromImage(buffer);}
        graphics.DrawImage(source,new Rectangle(0,0,w,h),new Rectangle(region.X-origin.X,region.Y-origin.Y,region.Width,region.Height),GraphicsUnit.Pixel);
    }


    /* 把合成帧里的某一块原样搬进这个通道自己的小图
     * ★ v5.6：用指针逐行搬（120x120 / 300x126 都是 0.1ms 级），
     *   不用 Graphics.DrawImage —— 两个线程同时用 GDI+ 会互相等锁，实测能把抓屏拖到 12ms */
    unsafe void CopyInto(Bitmap src, Rectangle r, ref Bitmap dst, ref Graphics dg)
    {
        BitmapData sd = null, dd = null;
        try
        {
            if (src == null || r.Width <= 0 || r.Height <= 0) return;
            int ox = r.X - mergeRect.X, oy = r.Y - mergeRect.Y;
            if (ox < 0 || oy < 0 || ox + r.Width > src.Width || oy + r.Height > src.Height) return;
            if (dst == null || dst.Width != r.Width || dst.Height != r.Height)
            {
                if (dg != null) { try { dg.Dispose(); } catch { } dg = null; }
                if (dst != null) { try { dst.Dispose(); } catch { } }
                dst = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
                dg = Graphics.FromImage(dst);
            }
            sd = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            dd = dst.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            byte* sp = (byte*)sd.Scan0, dp = (byte*)dd.Scan0;
            int copy = r.Width * 3;
            for (int y = 0; y < r.Height; y++)
            {
                byte* s = sp + (long)(y + oy) * sd.Stride + (long)ox * 3;
                byte* d = dp + (long)y * dd.Stride;
                for (int i = 0; i < copy; i++) d[i] = s[i];
            }
        }
        catch { }
        finally
        {
            if (sd != null) { try { src.UnlockBits(sd); } catch { } }
            if (dd != null) { try { dst.UnlockBits(dd); } catch { } }
        }
    }

    /* 检测线程：抓一帧 → 红叉判断（确认命中就立刻出声，不等界面） */

    readonly SightEvidence sightEvidence;
    Rectangle sightCaptureRegion;

    void MarkerTickWorkerCore()
    {
        if(!MultiplayerAllowed())return;
        int context=mpGeneration;
        long captureStarted=System.Diagnostics.Stopwatch.GetTimestamp();
        CaptureShared();
        long captured=System.Diagnostics.Stopwatch.GetTimestamp();
        if(!MultiplayerAllowed() || context!=mpGeneration)return;
        bool stillVisible = false;
        bool checkContinuation = mpMarkerLatch.CheckContinuation(Environment.TickCount);
        bool useMarker = UseMarkerNow();
        bool mintSight = false;
        bool headshot = useMarker && HeadshotMarkerVision.Scan(markBuf,out mintSight);
        int markerNow=Environment.TickCount;
        bool recentMintSight=mpMarkerLatch.TrackMintSight(mintSight,markerNow);
        string detector=headshot?"内圈爆头":null;
        bool longHeadshot=useMarker && !headshot && HeadshotMarkerVision.OutlinedWideMarker(markBuf,recentMintSight);
        headshot|=longHeadshot;
        bool supplemental = false;
        if(longHeadshot)detector="描边长臂";
        bool ordinary = useMarker && !headshot && MarkerScan(checkContinuation,out stillVisible,out supplemental,out detector);
        bool now = headshot || ordinary;
        if(headshot)
        {
            Array.Clear(markArmPx,0,markArmPx.Length);
            markCenterPx=0;
        }
        long scanned=System.Diagnostics.Stopwatch.GetTimestamp();
        int nowMs = Environment.TickCount;
        bool redCandidate=(headshot || Math.Min(Math.Min(markArmPx[0],markArmPx[1]),Math.Min(markArmPx[2],markArmPx[3]))>=MARK_ARM_MIN && markCenterPx<=MARK_CENTER_MAX);
        if(redCandidate){if(mpCandidateFirst==0)mpCandidateFirst=scanned;mpCandidateSeenAt=nowMs;}else if(unchecked(nowMs-mpCandidateSeenAt)>120)mpCandidateFirst=0;
        if(mpNeedsBaseline)
        {
            sightEvidence.Reset();
            mpNeedsBaseline=false;
            mpMarkerLatch.Reset(nowMs,false);
            mpHudKillLatch.Reset();
            reticlePriority.Reset();
            mpMarkerLatch.TrackMintSight(mintSight,nowMs);
            ScanMpMedal(nowMs);
            return;
        }
        markShown = now;
        markCycleCount++;
        bool accepted=mpMarkerLatch.Observe(now,stillVisible,nowMs,MARK_CONFIRM,MARK_REARM_MS,supplemental);
        // Weaker long-arm evidence selects a cue once the marker is accepted.
        bool wideHeadshot=longHeadshot || accepted && !headshot && HeadshotMarkerVision.WideMarkerAfterKill(markBuf,recentMintSight);
        headshot|=wideHeadshot;
        string hudSource=null;
        bool markerAccepted=accepted,colorCross=false,suppressed=false;
        int specialized=recentMintSight && accepted?(headshot?2:1):0;
        bool freshSkull=false;
        int profileType=0,geometryType=0;
        double bodyFit=0,headFit=0;
        if(mpHudShared && useMarker)
        {
            MpHudKillSample sample=ReadMpHudSample();
            bool scoreWide=(sample.ScoreX!=0 || mpHudKillLatch.ScorePending) &&
                HeadshotMarkerVision.WideMarkerAfterKill(markBuf,true);
            int choice=mpHudKillLatch.Observe(sample,nowMs,accepted,accepted && headshot,
                MpHudKillVision.SupportingCross(markBuf),scoreWide);
            if(mpHudKillLatch.CandidateEvidence!=null)Log("[击杀兜底候选] "+mpHudKillLatch.CandidateEvidence);
            freshSkull=mpHudKillLatch.FreshSkull;
            accepted=choice!=0;
            headshot=choice==2;
            if(accepted)hudSource=mpHudKillLatch.Source;
        }
        if(useMarker)
        {
            int shape=ReticleGeometry.Classify(markBuf,out colorCross,out profileType,out bodyFit,out headFit);
            geometryType=shape;
            if(specialized!=0)specialized=ReticleGeometry.RefineConfirmedType(markBuf,specialized);
            if(recentMintSight)shape=0;
            if(!colorCross && specialized==0 && (hudSource==null || hudSource=="准星"))accepted=false;
            bool neutral=!colorCross && specialized==0 && reticlePriority.CheckNeutral(nowMs) && ReticleGeometry.HasNeutralMarker(markBuf);
            if(mpHudShared && mpHudKillLatch.EndedLife)reticlePriority.DiscardScoreCandidate();
            int final=reticlePriority.Observe(shape,nowMs,accepted?(headshot?2:1):0,hudSource??"准星",specialized,colorCross,neutral);
            if(final!=0 && (reticlePriority.Source=="红叉形状" || reticlePriority.Source=="准星红叉"))
                final=ReticleGeometry.ResolveType(final,profileType,freshSkull);
            accepted=final!=0;headshot=final==2;
            if(accepted)hudSource=reticlePriority.Source;
        }
        if(accepted)
        {
            // ★ v5.5：在这里【立刻播声音】，不等 UI 线程（otherwise 会被击杀栏那一帧挡住 10~20ms）
bool sameAsFeed=PairSuppressed("mark",nowMs);
            suppressed=sameAsFeed;
            bool multi = (lastKillAtMs != 0 && (nowMs - lastKillAtMs) <= MARK_MULTI_WINDOW_MS);
            string why = hudSource!=null && hudSource!="准星" ?
                (headshot?"爆头击杀(":"普通击杀(")+hudSource+")" :
                headshot ? (wideHeadshot ? "爆头红叉(长臂)" : "爆头红叉(准星击杀标记)") :
                "红叉(准星击杀标记) ★ 四臂=" + markArmPx[0] + "/" + markArmPx[1] + "/" + markArmPx[2] + "/" + markArmPx[3]
                + " 中心=" + markCenterPx + "（阈值 臂≥" + MARK_ARM_MIN + " 中心≤" + MARK_CENTER_MAX + "）";
            bool played = false;
            string playedFile = killSound;
            if (sameAsFeed) { supMarkCount++; }
            else
            {
                played = true;
                lastMarkFireAt = nowMs; lastKillAtMs = nowMs; lastTrigger = nowMs;
                int pt0 = Environment.TickCount;long submitStarted=System.Diagnostics.Stopwatch.GetTimestamp();
                try { MpKillCue cue = PlayAcceptedKillCue(multi,headshot); playedFile = cue.Path; if(mpHudShared && useMarker)mpHudKillLatch.NoteConfirmedKill(nowMs); }
                catch { }
                long submitted=System.Diagnostics.Stopwatch.GetTimestamp();
                Log("[击杀时序v10.7] 本帧抓屏="+KillMs(captureStarted,captured).ToString("F2")+"ms 结构计算="+KillMs(captured,scanned).ToString("F2")+"ms 红色候选到结构通过="+(mpCandidateFirst==0?0:KillMs(mpCandidateFirst,scanned)).ToString("F2")+"ms 播放提交="+KillMs(submitStarted,submitted).ToString("F2")+"ms 路径="+mpLastAudioRoute+"（均非耳听总延迟）"+" 来源="+(hudSource??"准星")+" 普通拟合="+bodyFit.ToString("F3")+" 爆头拟合="+headFit.ToString("F3")+" 轮廓/几何/瞄具="+profileType+"/"+geometryType+"/"+specialized+" 本次本人行骷髅="+freshSkull);
                mpCandidateFirst=0;
                playedAtMs = pt0;
                if (gameMode == 0) NoteMyKill(nowMs);   // ★ v5.6：喂给"三杀 BGM"的人头计数
                Log("★★ "+(hudSource??"准星")+"→播放已提交（检测线程直出，不等界面；播放提交调用耗时 " + (Environment.TickCount - pt0) + "ms）");
            }
            Bitmap snap = null;
            try { if (markBuf != null) snap = (Bitmap)markBuf.Clone(); } catch { }
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke((MethodInvoker)delegate { if(context==mpGeneration && gameMode==0 && enabled)OnMarkFire(nowMs,snap,played,why,sameAsFeed,playedFile);else if(snap!=null)snap.Dispose(); });
                else if (snap != null) snap.Dispose();
            }
            catch { if (snap != null) { try { snap.Dispose(); } catch { } } }
        }
        // Copy pixels after the normal audio submission, while this capture is still owned.
        if(useMarker)
        {
            var reading=new SightEvidence.Reading{Tick=nowMs,Region=sightCaptureRegion,
                Detector=detector,Mint=mintSight,RecentMint=recentMintSight,MarkerAccepted=markerAccepted,
                WideType=wideHeadshot,ColorCross=colorCross,Profile=profileType,Geometry=geometryType,
                BodyFit=bodyFit,HeadFit=headFit,Specialized=specialized,Suppressed=suppressed,
                A=markArmPx[0],B=markArmPx[1],C=markArmPx[2],D=markArmPx[3],Center=markCenterPx};
            sightEvidence.Observe(markBuf,reading,accepted && hudSource=="准星红叉" && geometryType==0);
        }
        else sightEvidence.Reset();
        ScanMpMedal(nowMs);
        // 每 3 秒把当前读数写进日志（万一框没对准准星，日志里就能看出来）
        if (markStateLogAt == 0 || nowMs - markStateLogAt >= 3000)
        {
            markStateLogAt = nowMs;
            Rectangle mr = MarkRect();
            // 顺便量一下真实节拍：抓一帧 + 判断一共多久，以及实际隔多久跑一次
            if (markCyclePrev != 0)
            {
                double d = (nowMs - markCyclePrev) / Math.Max(1, markCycleCount);
                markRealMs = markRealMs == 0 ? d : markRealMs * 0.5 + d * 0.5;
            }
            markCyclePrev = nowMs; markCycleCount = 0;
            // ★ v6.9.1 把"两轮之间实际隔了多久"写出来 —— 红叉响应快慢就取决这个数
            string gapInfo = mkGapN > 0
                ? ("  循环间隔=平均" + ((double)mkGapSum / mkGapN).ToString("0.0") + "ms/最大" + mkGapMax + "ms（" + mkGapN + "轮）")
                : "";
            // ★ v6.9.2 抓屏耗时 + 自动让路判断（录屏软件在抢画面时，这里会明显变大）
            double capAvg = capN > 0 ? (double)capSum / capN : 0;
            string capInfo = capN > 0
                ? ("  抓屏=平均" + capAvg.ToString("0.0") + "ms/最大" + capMax + "ms" + (capSlowMode ? "  ⚠省屏模式(已让路)" : ""))
                : "";
            if (capN > 0)
            {
                // 抓屏平均超过 12ms（正常 6~8ms）= 有东西在和它抢画面（录屏/OBS 最常见）→ 进入省屏模式
                if (!capSlowMode && capAvg > capSlowThrMs)
                {
                    capSlowMode = true; capSlowLogAt = Environment.TickCount;
                    Log("⚠ 检测到抓屏明显变慢（平均 " + capAvg.ToString("0.0") + "ms，正常 6~8ms）——多半是 OBS/录屏正在抢画面。"
                        + "已自动进入【省屏模式】：终极技能抓屏降到 3 倍间隔、检测框预览暂停，把抓屏机会优先留给红叉（红叉响应不受影响）。");
                    FlushLog();
                }
                else if (capSlowMode && capAvg < 9.0 && Environment.TickCount - capSlowLogAt > 10000)
                {
                    capSlowMode = false;
                    Log("✔ 抓屏已恢复（平均 " + capAvg.ToString("0.0") + "ms）→ 退出省屏模式，终极技能恢复正常采样。");
                    FlushLog();
                }
            }
            Log("[标记] 四臂=" + markArmPx[0] + "/" + markArmPx[1] + "/" + markArmPx[2] + "/" + markArmPx[3]
                + " 中心=" + markCenterPx + "  屏幕上" + (now ? "有击杀标记 ★" : "没有标记")
                + "  框=(" + mr.X + "," + mr.Y + ") " + mr.Width + "x" + mr.Height
                + "  节拍=" + MARK_SAMPLE_MS + "ms 实际" + markRealMs.ToString("0.0") + "ms（含抓屏 " + lastMergeMs + "ms）"
                + gapInfo + capInfo + "  启用=" + (enabled ? "是" : "否"));
            mkGapSum = 0; mkGapN = 0; mkGapMax = 0;      // 统计清零，下次再算
            capSum = 0; capN = 0; capMax = 0;
        }
    }

    void MarkerTickWorker()
    {
        lock(mpStateLock)
        {
            if(!MultiplayerAllowed())
            {if(mpWasActive){ResetMpRuntime();mpWasActive=false;}return;}
            mpWasActive=true;
            try{MarkerTickWorkerCore();}catch(Exception ex){ResetMpRuntime();if(unchecked(Environment.TickCount-mpCaptureWarning)>5000){mpCaptureWarning=Environment.TickCount;Log("[多人] 本帧无效："+ex.Message);}}
        }
    }
    int mpCaptureWarning;


    /* UI 线程：红叉的记账（音效已经在检测线程里立刻播过了） */
    void OnMarkFire(int nowMs, Bitmap snap, bool played, string why, bool sameAsFeed, string playedFile, bool battleFeed=false)
    {
        try
        {
            if(battleFeed)sigFeedCount++;else sigMarkCount++;
            if (sameAsFeed)
            {
                Log("🔗 这次【红叉】与 " + (nowMs - lastFeedFireAt) + "ms 前的【击杀栏】是同一次击杀 → 只算一次，不重复响");
            }
            else if (played)
            {
                killCount++;
                lastReason = why + " @ " + DateTime.Now.ToString("HH:mm:ss");
                if (snap != null) SaveCropAsync(snap, killCount);
                int uiLag = playedAtMs != 0 ? (Environment.TickCount - playedAtMs) : 0;
                Log("★★★ 判定击杀 #" + killCount + " [" + why + "] → 播放音效  [模式=" + (gameMode == 1 ? "使命战场" : "多人")
                    + "  用的音效=" + ShowPath(playedFile) + "]   （" + (battleFeed?"战场淘汰栏":"红叉") + "线程直出，不等界面；界面记账比出声晚 " + uiLag + "ms）");
            }
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 红叉处理失败: " + ex.Message); }
        finally { if (snap != null) { try { snap.Dispose(); } catch { } } }
    }

    void StartCfgWatch()
    {
        try
        {
            try { if (File.Exists(cfgPath)) { cfgWriteTime = File.GetLastWriteTimeUtc(cfgPath); cfgWriteLen = new FileInfo(cfgPath).Length; } } catch { }
            cfgWatch = new Timer();
            cfgWatch.Interval = 700;
            cfgWatch.Tick += delegate { CheckCfgExternalChange(); };
            cfgWatch.Start();
        }
        catch { }
    }

    string ShowPath(string p) { return string.IsNullOrEmpty(p) ? "(未设置)" : p; }

    void CheckCfgExternalChange()
    {
        if(calibrationEditing)return;

        if(cfgReloading || !File.Exists(cfgPath))return;
        try
        {
            DateTime stamp=File.GetLastWriteTimeUtc(cfgPath);long length=new FileInfo(cfgPath).Length;
            if(stamp==cfgWriteTime && length==cfgWriteLen){cfgPendingStamp="";CheckTemplateChanges();return;}
            string pending=stamp.Ticks+":"+length;
            if(cfgPendingStamp!=pending){cfgPendingStamp=pending;return;}
            string[] content=File.ReadAllLines(cfgPath,Encoding.UTF8);
            if(File.GetLastWriteTimeUtc(cfgPath)!=stamp || new FileInfo(cfgPath).Length!=length)return;
            if(content.Length<2 || !Array.Exists(content,delegate(string line){return line.Contains("=");}))throw new InvalidDataException("配置尚未完整写入");
            cfgReloading=true;StopModeAudio("重载配置");
            cfgInputLines=content;LoadConfig();cfgInputLines=null;
            ResetDetectionState();ReloadUltRefs();LoadDeathReplayTemplate();MaybeWarmSounds();

            ApplyConfigToUI();UpdateBoxOverlay();
            cfgWriteTime=stamp;cfgWriteLen=length;cfgPendingStamp="";cfgReloadCount++;templateSignature=CurrentTemplateSignature();
            Log("[v10.4] 配置与模板已重新载入（读取不回写）");
        }
        catch(Exception ex){Log("配置重载未完成，保留已有设置："+ex.Message);}
        finally{cfgInputLines=null;cfgReloading=false;}
    }


    /* 声音设置那一栏的标题：两个模式各写各的（文件 + 音量），换完立刻变 */
    void UpdateSoundTitle()
    {
        try
        {
            Control[] g1 = Controls.Find("gSound", true);
            if (g1.Length > 0)
            {
                g1[0].Text = "② 多人 · 击杀 / 连杀共用音效 · " + (string.IsNullOrEmpty(mpKillSound) ? "(未设置)" : Path.GetFileName(mpKillSound)) + "  音量=" + mpKillVol + "%";
            }
            Control[] g2 = Controls.Find("gSoundBr", true);
            if (g2.Length > 0)
            {
                g2[0].Text = "② 战场 · 击杀音效（可换文件 + 音量）· 现在用：击杀=" + (string.IsNullOrEmpty(brKillSound) ? "(未设置)" : Path.GetFileName(brKillSound))
                           + "  击倒=" + (string.IsNullOrEmpty(knockSound) ? "(未设置)" : Path.GetFileName(knockSound))
                           + "  音量=" + brKillVol + "% / " + knockVol + "%";
            }
            soundTitleCache = "";
        }
        catch { }
    }

    /* 换音效 / 改音效后立即生效：写进对应的那一套 + 存盘 + 记日志，不需要再点"保存配置"
     * kind 直接指定槽位（v5.0 两页分开后不再依赖"当前模式"）：mpkill/brkill/brmulti/icon/icon2 */
    void ApplySoundChange(string kind)
    {
        if (ApplyMpProgressSoundChange(kind)) return;
        // Audio cache is keyed by file and volume; changes take effect without reparsing every trigger.

        try
        {
            string v = "", name = "", scope = "", old = "";
            if (kind == "mpkill") { v = txtKill == null ? "" : txtKill.Text.Trim(); old = mpKillSound; if (v == old) { UpdateSoundTitle(); return; } mpKillSound = v; name = "击杀音效"; scope = "多人模式"; }
            else if (kind == "mpheadshot")
            {
                if(soundBoxSyncing || !calibReady)return;
                v=mpHeadshotBox.Text.Trim();
                lock(mpStateLock){if(v==mpHeadshotSound)return;mpHeadshotSound=v;}
                name="爆头击杀音效";scope="多人模式";
            }
            else if (kind == "brheadshot")
            {
                if(soundBoxSyncing || !calibReady)return;
                v=brHeadshotBox.Text.Trim();
                if(v==brHeadshotSound)return;
                brHeadshotSound=v;name="战场爆头音效";scope="使命战场";
            }
            else if (kind == "brkill") { v = txtBrKill == null ? "" : txtBrKill.Text.Trim(); old = brKillSound; if (v == old) { UpdateSoundTitle(); return; } brKillSound = v; name = "战场击杀音效"; scope = "使命战场"; }
            else if (kind == "brmulti") { v = txtBrMulti == null ? "" : txtBrMulti.Text.Trim(); old = knockSound; if (v == old) { UpdateSoundTitle(); return; } knockSound = v; name = "战场击倒音效"; scope = "使命战场（上方出现红底小人时播放）"; }
            else if (kind == "icon") { v = txtIcon == null ? "" : txtIcon.Text.Trim(); old = iconSound; if (v == old) { UpdateSoundTitle(); return; } iconSound = v; name = "破甲音效"; scope = "两个模式共用（仅使命战场生效）"; }
            else if (kind == "icon2") { v = txtIcon2 == null ? "" : txtIcon2.Text.Trim(); old = icon2Sound; if (v == old) { UpdateSoundTitle(); return; } icon2Sound = v; name = "图标2音乐"; scope = "两个模式共用（仅使命战场生效）"; }
            else return;
            ApplyModeToActiveIfNeeded(kind);
            WriteConfig();
            if (v.Length == 0) Log("✔ 已清空" + name + "（" + scope + "）—— 以后不再播放它");
            else if (!File.Exists(v)) Log("⚠ 已设置" + name + "（" + scope + "）= " + v + "  ← 这个文件不存在，播放时会没声音（请检查路径/文件名）");
            else Log("✔ 已更换" + name + "（" + scope + "，立即生效，不用点保存）= " + v);
            UpdateSoundTitle();
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 换音效失败: " + ex.Message); }
    }

    /* 如果改的正好是"当前模式正在用的那套"，把生效值同步过去（否则要切模式才生效） */
    void ApplyModeToActiveIfNeeded(string kind)
    {
        if (gameMode == 0)
        {
            if (kind == "mpkill") { killSound = multiSound = mpKillSound; killVol = multiVol = mpKillVol; }
        }
        else
        {
                    if (kind == "brkill") { killSound = brKillSound; multiSound = brKillSound; }   // ★ v8.3 战场两个变量都要同步（否则连杀时还在播旧音效 = 你遇到的"混杂"）
            else if (kind == "brmulti") { knockSound = (txtBrMulti == null ? "" : txtBrMulti.Text.Trim()); }
        }
    }

    /* 文本框改完也立即生效：粘贴/输完 0.8 秒自动生效，回车或鼠标移开同样生效；双击等于"浏览…" */
    TextBox pendingSoundBox = null;
    string pendingSoundKind = "";
    Timer soundDeb;

    void HookSoundBox(TextBox box, string kind)
    {
        if (box == null) return;
        box.Leave += delegate { ApplySoundChange(kind); };
        /* ★ v8.2 战场音效"输入即生效"：文本框内容一变（粘贴/输入路径）就自动提交，不用按回车、不用点别处。
           只对【战场】的两个音效框生效 —— 多人模式的代码一行不动。300ms 防抖，边打字边生效不会卡。 */
        if (kind == "brkill" || kind == "brmulti")
        {
            Timer sndDeb = new Timer();
            sndDeb.Interval = 300;
            sndDeb.Tick += delegate { sndDeb.Stop(); ApplySoundChange(kind); };
            box.TextChanged += delegate { if (!calibReady) return; sndDeb.Stop(); sndDeb.Start(); };
        }
        box.TextChanged += delegate
        {
            try
            {
                if (soundBoxSyncing) return;      // 是程序自己在填框，不算用户换音效
                pendingSoundBox = box; pendingSoundKind = kind;
                if (soundDeb == null)
                {
                    soundDeb = new Timer();
                    soundDeb.Interval = 800;
                    soundDeb.Tick += delegate { soundDeb.Stop(); ApplyPendingSoundBox(); };
                }
                soundDeb.Stop(); soundDeb.Start();
            }
            catch { }
        };
        box.KeyDown += delegate (object s, KeyEventArgs ke)
        {
            if (ke.KeyCode == Keys.Enter) { ApplySoundChange(kind); ke.SuppressKeyPress = true; }
        };
        box.DoubleClick += delegate { BrowseInto(box, kind); };
    }

    /* 输入停下来 0.8 秒：如果框里已经是一个真实存在的文件，就直接换上（不用回车、不用点保存） */
    void ApplyPendingSoundBox()
    {
        try
        {
            if (soundBoxSyncing) return;
            if (pendingSoundBox == null) return;
            string v = pendingSoundBox.Text.Trim();
            if (v.Length == 0) return;        // 清空要等回车/移开焦点，避免边删边生效
            if (!File.Exists(v)) return;      // 还没输完整，等回车/移开焦点再提示
            ApplySoundChange(pendingSoundKind);
        }
        catch { }
    }

    /* 模式切换前，把界面上还没"回车确认"的输入收进内存，避免白改 */
    void CommitSoundBoxesSilent()
    {
        try
        {
            /* ★ v5.0：两页各有自己的输入框，必须按"页面归属"存，不能按"当前模式"存
             *（否则第一页的多人音效会被塞进战场那一套，或反过来） */
            if (txtKill != null) mpKillSound = txtKill.Text.Trim();
            CommitMpProgressBoxes();
            if(mpHeadshotBox!=null)mpHeadshotSound=mpHeadshotBox.Text.Trim();
            if(brHeadshotBox!=null)brHeadshotSound=brHeadshotBox.Text.Trim();
            if (txtBrKill != null) brKillSound = txtBrKill.Text.Trim();
            if (txtBrMulti != null) knockSound = txtBrMulti.Text.Trim();
            if (txtIcon != null && txtIcon.Text.Trim().Length > 0) iconSound = txtIcon.Text.Trim();
            if (txtIcon2 != null && txtIcon2.Text.Trim().Length > 0) icon2Sound = txtIcon2.Text.Trim();
        }
        catch { }
    }

    /* ==================== 声音 ==================== */
    /* MP3/其它格式用 WPF MediaPlayer 播放：win10/11 的 MCI 基本不支持 MP3（实测 open 返回 277） */
    int wpfMusicCheckAt = 0;
    System.Windows.Media.MediaPlayer wpfSfx;
    System.Windows.Media.MediaPlayer wpfMusic;
    /* ★ v9.1 音效(WPF)自检：MP3 播完后 1.5 秒看一眼播放位置，没动过就自动改用 MCI 再播 */
    int wpfSfxCheckAt = 0;
    string wpfSfxCheckLabel = "";
    string wpfSfxLastFile = "";

    /* ==================== ★ v5.6 三杀 BGM（多人模式专属）====================
     * 规则（按你的要求）：
     *   一条命里 三杀判定秒数 内拿到 三杀需击杀数 个人头 → 开始播 BGM（循环可选）
     *   路径留空 = 不播，只在日志提示（等你想好放哪首歌，把路径填进 config.ini 的 三杀音乐= 即可）
     *   可以随时手动暂停/继续（界面按钮 / 托盘菜单 / Ctrl+Alt+B）
     *   没有手动暂停时：主控被击杀 → 音乐立刻停
     *   被击杀同时清零"这一条命的人头"，所以必须一条命里连拿 3 个才算 */
    string bgmPath = "";
    int bgmVol = 80;
    bool bgmEnabled = true, bgmLoop = true, bgmManualPaused = false, bgmPlaying = false;
    bool bgmPauseAutoStart = false;             // ★ v7.1 手动暂停后，三杀达成是否照样自动开播（0=老行为暂停即拦截）
    string bgmPreparedPath = "";                // ★ v7.1 已"常驻打开"的 BGM 路径（降低开播延迟的关键，见 PrepareBgm）
    int bgmWindowSec = 15, bgmNeedKills = 3;
    string ph1 = "", ph2 = "", ph3 = "";        // 预留功能位（暂未使用，只为占位/存配置）
    readonly int[] myKillTimes = new int[12];
    int myKillCount = 0;
    int lastDeathAt = 0, lastDeathLogAt = 0;
    int deathRedMin = 100;                       // ★ v6.9.3 死亡判定：那一行【左半】至少要有多少红字像素（可配置）
    int deathRightGoldMin = 60;                  // ★ v6.9.4 死亡判定：那一行【右半】至少要有多少金色像素（你的名字在右边）
    int deathNearMissAt = 0;                     // ★ v6.9.3 "差一点算死亡"的日志节流
    int deathLooseLogAt = 0;                     // ★ v6.9.5 "疑似死亡行（松阈值）"的日志节流
    int lastVictimFp = 0;                        // "我是被杀者"那一行的红字指纹（变了=又死了一次）
    int bgmCheckAt = 0;                          // 开播 1.5 秒后自查"音乐是不是真的在响"
    int bgmEmptyWarnAt = 0;                      // "还没选歌"的提示别刷屏（8 秒最多一行）
    System.Windows.Media.MediaPlayer bgmPlayer;
    Label lblBgm;                                // 界面上显示"BGM 状态"的那一行

    void UiPost(MethodInvoker a)
    {
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); else a(); }
        catch { }
    }

    /* 记一个人头（只多人模式）：够了就开播 */

    void NoteMyKill(int nowMs)
    {
        if (gameMode != 0 || !enabled) return;
        int generation=bgmGeneration;
        if (myKillCount < myKillTimes.Length) myKillTimes[myKillCount++] = nowMs;
        else
        {
            for (int i = 1; i < myKillTimes.Length; i++) myKillTimes[i - 1] = myKillTimes[i];
            myKillTimes[myKillTimes.Length - 1] = nowMs;
        }
        if (!bgmEnabled) return;
        int win = Math.Max(2, bgmWindowSec) * 1000;
        int n = 0;
        for (int i = 0; i < myKillCount; i++) if (nowMs - myKillTimes[i] <= win) n++;
        // ★ v7.1 降低开播延迟：还差 1 杀就提前把歌"打开好"（Open 是异步 IO+解码，MP3 第一次要几百毫秒；
        //   预载之后真正达成三杀那一刻只剩 Position=0 + Play，按下就响）
        if (!string.IsNullOrEmpty(bgmPath) && n == Math.Max(2, bgmNeedKills) - 1)
            UiPost(delegate { if(generation!=bgmGeneration || gameMode!=0)return;try { PrepareBgm(bgmPath); } catch { } });
        if (n < Math.Max(2, bgmNeedKills)) return;
        if (bgmPlaying && !bgmManualPaused) return;   // 正在播（非暂停）：不重头再来
        // ★ v7.1 修复：手动暂停时 bgmPlaying 仍是 true —— 以前这一行会把暂停状态也挡掉，
        //   连下面"暂停拦截"的提示都走不到，三杀永远不响（这就是"暂停后无法自动触发"的另一半原因）。
        //   现在：暂停 + 勾了「照样自动开播」→ 继续往下走 StartBgm（重头开播并解除暂停）；
        //         暂停 + 没勾 → 拦截并提示（这条提示以前根本不可达）。
        if (bgmManualPaused && !bgmPauseAutoStart)
        {
            if (nowMs - lastDeathLogAt > 1500)
            {
                lastDeathLogAt = nowMs;
                Log("♪ 三杀达成（" + n + " 杀/" + bgmWindowSec + " 秒），但你已经手动暂停了 BGM → 不自动播放（想要暂停也照播：勾选「手动暂停后，三杀照样自动开播」）");
            }
            return;
        }
        // ★ v7.1 勾了「手动暂停后，三杀照样自动开播」：暂停只代表"停当前这首歌"，
        //   不拦截下一次三杀 —— StartBgm 会解除暂停并从头开播。
        int nFinal = n;
        UiPost(delegate { if(generation==bgmGeneration && enabled && gameMode==0)StartBgm(nFinal); });
    }




    /* ★ v7.1 把 BGM 文件"常驻打开"：已经打开过同一路径就绝不再 Stop+Close+Open。
     * 为什么这是 BGM 慢半拍的主因：WPF MediaPlayer 的 Open() 是异步 IO+解码准备，
     * MP3 第一次打开要几百毫秒 —— 以前每次三杀都重新走一遍 Stop+Close+Open，
     * 三杀到出声就被拖慢一大截。现在：
     *   · 窗口内还差 1 杀时（NoteMyKill）就提前把文件打开好；
     *   · 播放/停止/死亡停都只 Stop 不 Close，文件保持"已打开"状态；
     *   · 触发那一刻只剩 Position=0 + Play，几乎零延迟。
     * 换了歌（路径变化）会自动重新打开，不影响换歌。 */
    void PrepareBgm(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (bgmPlayer == null)
        {
            bgmPlayer = new System.Windows.Media.MediaPlayer();
            bgmPlayer.MediaEnded += delegate
            {
                try
                {
                    if (bgmLoop && bgmPlaying)
                    {
                        bgmPlayer.Position = TimeSpan.Zero;
                        bgmPlayer.Play();
                    }
                    else { bgmPlaying = false; UpdateBgmLabel(); }
                }
                catch (Exception ex) { Log("⚠ BGM 循环重播失败: " + ex.Message); }
            };
        }
        if (bgmPreparedPath != path)
        {
            try { bgmPlayer.Stop(); } catch { }
            try { bgmPlayer.Close(); } catch { }
            bgmPlayer.Open(new Uri(path));
            bgmPreparedPath = path;
        }
    }

    /* 把"这一条 BGM 路径"确保打开好（在界面线程调用）—— StartBgm 和预载共用 */

    void StartBgm(int killsInWindow)
    {
        if (gameMode != 0) return;
        if (!bgmEnabled) return;
        bool test = killsInWindow <= 0;
        if (string.IsNullOrEmpty(bgmPath))
        {
            if (test) Log("⚠ 还没设置三杀 BGM 文件（config.ini 的 三杀音乐= 或界面上的「浏览…」）");
            else if (Environment.TickCount - bgmEmptyWarnAt > 8000)   // 没选歌时不要每杀一次就刷一行日志
            {
                bgmEmptyWarnAt = Environment.TickCount;
                Log("♪♫ 三杀达成（" + killsInWindow + " 杀/" + bgmWindowSec + " 秒内）！但还没设置 BGM 文件——" +
                    "想让它响，就在 config.ini 里把  三杀音乐=  填成歌曲路径（界面上也能选）");
            }
            return;
        }
        if (!File.Exists(bgmPath)) { Log("⚠ 三杀 BGM 文件不存在：" + bgmPath); FlushLog(); return; }
        // ★ v6.9.3 播放器所有操作都回到【界面线程】（和终极技能音频同一个道理：
        //   WPF 播放器有线程归属，跨线程调用会抛异常被吞掉 —— 那就会出现"看着播了其实没播/停不掉"）
        bgmPlaying = true; bgmManualPaused = false;
        bgmCheckAt = Environment.TickCount + 1500;
        int generation=bgmGeneration;
        OnUi(delegate ()
        {
            try
            {
                // ★ v7.1：已打开同一路径就直接用（不再 Stop+Close+Open），触发延迟从几百毫秒降到几十毫秒
                if(generation!=bgmGeneration || gameMode!=0 || (!test && !enabled))return;
                PrepareBgm(bgmPath);
                bgmPlayer.Position = TimeSpan.Zero;
                bgmPlayer.Volume = Math.Max(0.0, Math.Min(1.0, bgmVol / 100.0));
                bgmPlayer.Play();
                Log("♪♫ " + (test ? "试听三杀 BGM：" : "三杀达成（" + killsInWindow + " 杀 / " + bgmWindowSec + " 秒内）→ 开始播 BGM：") + bgmPath
                    + "   音量=" + bgmVol + "%" + (bgmLoop ? "  循环播放" : ""));
                FlushLog();
                UpdateBgmLabel();
            }
            catch (Exception ex) { bgmPlaying = false; Log("⚠ 三杀 BGM 播放失败: " + ex.Message); FlushLog(); }
        });
    }



    /* 状态文字：给 5 秒一次的状态日志用 */
    string BgmStateText()
    {
        string s = !bgmEnabled ? "已关闭"
            : string.IsNullOrEmpty(bgmPath) ? "没选歌"
            : bgmPlaying ? (bgmManualPaused ? "播放中(手动暂停)" : "播放中")
            : bgmManualPaused ? "手动暂停(不会自动开播)" : "待命";
        int win = Math.Max(2, bgmWindowSec) * 1000, n = 0;
        int nowT = Environment.TickCount;
        for (int i = 0; i < myKillCount; i++) if (nowT - myKillTimes[i] <= win) n++;
        return "BGM=" + s + "  " + bgmWindowSec + "秒内人头=" + n + "/" + bgmNeedKills;
    }

    /* 手动暂停/继续：暂停之后连"三杀达成"也不会自动开播，直到你继续为止 */
    void ToggleBgm()
    {
        if (gameMode != 0) { Log("（三杀 BGM 只在多人模式生效）"); return; }
        if (!bgmPlaying)
        {
            bgmManualPaused = !bgmManualPaused;
            Log(bgmManualPaused
                ? "⏸ 三杀 BGM 已手动暂停：达成三杀也不会自动播放（再按一次 / 再点一次解除）"
                : "▶ 三杀 BGM 已解除手动暂停：下次三杀会正常开播（现在没有在播）");
        }
        else if (!bgmManualPaused)
        {
            try { bgmPlayer.Pause(); } catch { }
            bgmManualPaused = true;
            Log("⏸ 三杀 BGM 已手动暂停（这时你被打死也不会去动它；再按一次继续）");
        }
        else
        {
            bgmManualPaused = false;
            try { bgmPlayer.Play(); } catch { }
            Log("▶ 三杀 BGM 继续播放");
        }
        FlushLog();
        UpdateBgmLabel();
    }

    /* ★ v6.9.3 停 BGM：必须回到【界面线程】执行。
     *   原因和终极技能音频一模一样：WPF 播放器有线程归属，它是在界面线程创建的（StartBgm 走 UiPost），
     *   而"死亡"这个判断跑在【检测线程】上 —— 以前直接在这里调 Stop()/Close() 会抛
     *   "调用线程无法访问此对象"的异常，被 catch{} 吞掉，于是【音乐根本没停】。
     *   现在统一丢到界面线程停，并且停止后做一次"到底停没停"的自检（读播放位置）。 */
    void StopBgm(string why)
    {
        OnUi(delegate ()
        {
            // ★ v7.1 只 Stop 不 Close：文件保持"已打开"，下一次三杀触发时直接 Play（不再等 Open）
            try { if (bgmPlayer != null) { bgmPlayer.Stop(); } }
            catch (Exception ex) { Log("⚠ 停三杀 BGM 失败: " + ex.Message); }
        });
        bgmPlaying = false;
        Log("⏹ 三杀 BGM 已停止（" + why + "）");
        UpdateBgmLabel();
        ScheduleBgmStopCheck(why);
    }

    /* 停止后 0.5 秒读两次播放位置：位置还在往前走 = 没停住（会明确写出来，不再靠猜） */
    void ScheduleBgmStopCheck(string why)
    {
        try
        {
            Timer t = new Timer();
            t.Interval = 500;
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                Log("🔎 BGM 停止自检（" + why + "）：" + PlayerStateNow(bgmPlayer));
                FlushLog();
            };
            t.Start();
        }
        catch { }
    }

    /* 主控被击杀（从击杀栏"我的名字在右边"那一行认出来） */

    void OnMyDeath(string how)
    {
        if (gameMode != 0) return;
        System.Threading.Interlocked.Increment(ref bgmGeneration);
        ResetMpProgressCount("玩家阵亡", false);
        EndUltRun("玩家阵亡",true);
        myKillCount = 0;                                  // 这一条命结束，人头重新算
        int now = Environment.TickCount;
        if (now - lastDeathAt < 1000) return;
        lastDeathAt = now;
        Log("☠ 检测到主控被击杀（" + how + "）→ 这一条命的人头清零");
        // ★ v6.9.3 按你的要求：死亡就【直接停 BGM】，并且不管它当时是不是手动暂停过 ——
        //   死了这一条命就结束，下一命重新算击杀、下次三杀还能正常开播。
        //   （以前的写法是"手动暂停时不动它"，于是你手动暂停过一次以后，死亡就不会停、也不清零。）
        if (bgmPlaying || bgmManualPaused)
        {
            bool wasPaused = bgmManualPaused;
            StopBgm("主控被击杀");
            bgmManualPaused = false;                      // 手动暂停状态一起清掉 → 下一命照常
            Log("（三杀 BGM " + (wasPaused ? "原本处于手动暂停，现在一起停掉并解除暂停" : "已随死亡停止") + "）");
        }
        Log("♪ 这一条命结束 → 三杀计数已清零，重新从 0/" + Math.Max(2, bgmNeedKills) + " 开始算");
        // ★ v6.8.4 修 bug：这一段以前被误放在 else if (bgmPlaying) 的大括号【里面】，
        //   结果"没配三杀 BGM"的时候你被打死，终极技能的音乐根本不会停（日志也不写）。
        //   现在提到外面：只要你死了，技能音频一律停 —— 这就是你要的"23 秒内死亡自动暂停音乐"。
        if (ultRunning)
        {
            ultRunning = false; ultArmed = false; ultFullFrames = 0;
            StopUltAudioAll("技能期间你被打死了", true);   // ★ v6.8.5 死亡两条都停（以前只停音乐，台词会接着响）
            Log("⚡ 终极技能音频已停止：你被打死了（☠ 死亡停止已生效：台词+背景音乐都停）");
        }
        FlushLog();
        UpdateBgmLabel();
    }


    void UpdateBgmLabel()
    {
        try
        {
            if (lblBgm == null) return;
            string st = !bgmEnabled ? "已关闭"
                : string.IsNullOrEmpty(bgmPath) ? "还没选歌（BGM 路径空着）"
                : bgmPlaying ? (bgmManualPaused ? "播放中 · 已手动暂停" : "播放中 ▶")
                : bgmManualPaused ? "已手动暂停（不会自动开播）"
                : "待命（一条命里 " + bgmWindowSec + " 秒拿下 " + bgmNeedKills + " 杀就播）";
            lblBgm.Text = "BGM 状态：" + st + (string.IsNullOrEmpty(bgmPath) ? "" : "    文件：" + ShowPath(bgmPath));
            if (btnBgmPause != null)
                btnBgmPause.Text = (bgmPlaying && !bgmManualPaused) ? "⏸ 暂停 BGM"
                    : bgmManualPaused ? "▶ 继续 BGM" : "⏸ 暂停 BGM";
        }
        catch { }
    }

    /* 试听三杀 BGM（等于手动放一次，用来试歌/试音量） */
    void TestBgm()
    {
        string f = txtBgm == null ? bgmPath : txtBgm.Text.Trim();
        if (string.IsNullOrEmpty(f)) { Log("⚠ 还没选三杀 BGM 文件"); FlushLog(); return; }
        if (gameMode != 0) { Log("（三杀 BGM 只在多人模式生效，切回第一页再试听）"); FlushLog(); return; }
        bgmPath = f;
        StartBgm(-1);
    }

    void PlayWithWpf(string file, string label, bool music, int vol = 100)
    {
        System.Windows.Media.MediaPlayer mp = music ? wpfMusic : wpfSfx;
        if (mp == null)
        {
            mp = new System.Windows.Media.MediaPlayer();
            if (music) wpfMusic = mp; else wpfSfx = mp;
            /* ★ v9.1 以前 MediaFailed 没人订阅——文件解不开码时一声不吭，日志还记"播放成功"。
               现在失败原因直接进日志（在哪个文件上失败就写哪个文件）。 */
            string failFile = file;
            mp.MediaFailed += (object o, System.Windows.Media.ExceptionEventArgs e) =>
                Log("⚠ WPF解码失败(" + (music ? "音乐" : "音效") + "): " + failFile + " → " + e.ErrorException.Message);
        }
        try { mp.Stop(); } catch { }
        try { mp.Close(); } catch { }
        mp.Open(new Uri(file));
        mp.Volume = Math.Max(0.0, Math.Min(1.0, vol / 100.0));
        mp.Play();
        Log("♪ 播放" + (label.Length > 0 ? " " + label : "") + "：" + file + "   音量=" + vol + "%（WPF）");
        if (music) { wpfMusicCheckAt = Environment.TickCount + 1500; icon2MusicPaused = false; }   // 1.5秒后自查；新音乐从"未暂停"开始
    }

    /* ★ v9.1 MP3 等非WAV 音效统一在【界面线程】播（MediaPlayer 只能在界面线程用，
       以前从红叉扫描线程直接碰它 → "调用线程无法访问此对象"异常 → 回退MCI → 没声）。
       播完 1.5 秒自检：播放位置没动过 = 没响 → 自动改用 MCI 兜底再播一次。 */
    void PlayMp3OnUi(string file, string label, int vol)
    {
        try
        {
            PlayWithWpf(file, label, false, vol);
            wpfSfxCheckAt = Environment.TickCount + 1500;
            wpfSfxCheckLabel = label;
            wpfSfxLastFile = file;
        }
        catch (Exception wex)
        {
            Log("⚠ WPF播放失败，改用MCI: " + wex.Message);
            PlayWithMci(file, label);
        }
    }

    /* ★ v9.1 MCI 兜底：以前 open/play 的返回码直接扔掉，失败也无声无息；现在失败原因进日志 */
    void PlayWithMci(string file, string label)
    {
        try
        {
            string alias = "xq" + (Environment.TickCount % 1000000);
            int r1 = mciSendString("open \"" + file + "\" alias " + alias, null, 0, IntPtr.Zero);
            if (r1 != 0) { Log("⚠ MCI打开失败(返回码" + r1 + ")：" + file); return; }
            int r2 = mciSendString("play " + alias, null, 0, IntPtr.Zero);
            if (r2 != 0) { Log("⚠ MCI播放失败(返回码" + r2 + ")：" + file); try { mciSendString("close " + alias, null, 0, IntPtr.Zero); } catch { } return; }
            mciAliases.Add(alias); mciTimes.Add(Environment.TickCount);
            Log("♪ 播放" + (label.Length > 0 ? " " + label : "") + "：" + file + "（MCI兜底，不支持调音量）");
        }
        catch (Exception ex) { Log("⚠ MCI异常: " + ex.Message); }
    }

    void PlaySoundFile(string file, string label = "", int vol = -1)
    {
        if (!soundEnabled) { Log("（启用声音=0，已跳过播放）"); return; }
        if (vol < 0) vol = 100;
        if (vol > 100) vol = 100;
        if (string.IsNullOrEmpty(file)) { Log("⚠ 没有设置音效" + (label.Length > 0 ? "（" + label + "）" : "") + "，本次不播放"); FlushLog(); return; }
        if (vol == 0) { Log("（音量=0%，本次不播放" + (label.Length > 0 ? " " + label : "") + "）"); return; }
        if(TryMpKillAudio(file,label,vol))return;
        if(TryKnockAudio(file,label,vol))return;
        if(TryBattleKillAudio(file,label,vol))return;
        try
        {
            if (!File.Exists(file)) { Log("⚠ 音效文件不存在" + (label.Length > 0 ? "（" + label + "）" : "") + ": " + file); FlushLog(); return; }
            if (file.ToLower().EndsWith(".wav"))
            {
                bool ok = PlayWavWithVolume(file, vol);
                if (!ok) ok = PlaySound(file, IntPtr.Zero, SND_ASYNC | SND_FILENAME | SND_NODEFAULT);   // 缩放失败就原样播
                if (!ok) Log("⚠ WAV播放失败(可能不是标准WAV)：" + file);
                else Log("♪ 播放" + (label.Length > 0 ? " " + label : "") + "：" + file + "   音量=" + vol + "%" + (lastPlayPeak >= 0 ? "（送出采样峰值 " + lastPlayPeak + "/32767）" : ""));
            }
            else
            {
                /* ★ v9.1 MP3 等非WAV必须走 WPF MediaPlayer，而它只能在界面线程用。
                   击杀音效经常从红叉扫描线程直出（延迟最低），以前在这里直接碰 WPF 播放器
                   → "调用线程无法访问此对象"异常 → 回退 MCI → 这条路也不响。
                   现在统一排到界面线程播（多花 1~2ms），播完 1.5 秒自检，没响自动走 MCI 兜底。 */
                int generation=System.Threading.Interlocked.CompareExchange(ref eventAudioGeneration,0,0);
                OnUi(delegate {if(generation==eventAudioGeneration && soundEnabled)PlayMp3OnUi(file,label,vol);});
            }
        }
        catch (Exception ex) { Log("播放失败: " + ex.Message); }
    }





    /* ==================== 带音量播放 WAV ====================
     * winmm 的 PlaySound 本身没有音量参数，所以这里把 WAV 的 PCM 采样按音量缩放后从内存播放（SND_MEMORY）。
     * 好处：还是原来的低延迟通路（和 PlaySound 播文件一样快），音量却是每个音效位独立的。 */
    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    static extern bool PlaySoundMem(IntPtr ptrMem, IntPtr hmod, uint fdwSound);

    byte[] wavRaw = null; string wavRawPath = null;
    string wavRawStamp = null;      // ★ v8.1 缓存对应文件的"大小|修改时间"指纹（内容变了要重读）
    static string WavStamp(string file){ try { FileInfo fi = new FileInfo(file); return fi.Length + "|" + fi.LastWriteTimeUtc.Ticks; } catch { return "?"; } }
    readonly List<GCHandle> wavPins = new List<GCHandle>();
    readonly List<int> wavPinTimes = new List<int>();

    bool PlayWavWithVolume(string file, int vol)
    {
        try { int peak;bool played=battleWavs.Play(file,vol,out peak);lastPlayPeak=peak;return played; }
        catch(Exception ex) {Log("[WAV缓存] "+ex.Message);return false;}
}
    
    /* 逐个试听：当前模式的击杀音效 → 连杀音效 → 破甲音效，各间隔 1.2 秒，便于逐一核对 */
    int soundTestStep = 0;
    Timer soundTestTimer;
    void StartSoundTest()
    {
        try
        {
            soundTestStep = 0;
            Log("===== 开始逐个试听（模式=" + (gameMode == 1 ? "使命战场" : "多人") + "）=====");
            Log("  击杀音效 = " + (string.IsNullOrEmpty(killSound) ? "(未设置)" : killSound));
            if(gameMode == 0) Log(mpKillSoundMode==1 ? "  试听一至五杀进阶音效，不改变实战计数" : "  连杀与击杀共用音效，每次击杀播放一次");
            Log("  破甲音效 = " + (gameMode == 1 ? (string.IsNullOrEmpty(iconSound) ? "(未设置)" : iconSound) : "(多人模式不生效)"));
            FlushLog();
            if (soundTestTimer == null)
            {
                soundTestTimer = new Timer();
                soundTestTimer.Interval = 1200;
                soundTestTimer.Tick += delegate
                {
                    try
                    {
                        if(gameMode==0 && mpKillSoundMode==1)
                        {
                            if(soundTestStep>=5){soundTestTimer.Stop();Log("===== 进阶试听结束（不改变计数） =====");return;}
                            PreviewMpProgress(soundTestStep);
                        }
                        else if (soundTestStep == 0) PlaySoundFile(killSound, "试听·当前模式击杀音效", killVol);
                        else if (soundTestStep == 1) { if(gameMode == 1) BattlePreviewArmor(iconSound,iconVol); else { soundTestTimer.Stop(); Log("===== 试听结束 ====="); return; } }
                        else if (soundTestStep == 2) { soundTestTimer.Stop(); Log("===== 试听结束 ====="); return; }
                        else { soundTestTimer.Stop(); Log("===== 试听结束 ====="); FlushLog(); return; }
                        FlushLog();
                    }
                    catch { }
                    soundTestStep++;
                };
            }
            soundTestTimer.Start();
        }
        catch (Exception ex) { Log("试听失败: " + ex.Message); }
    }

void CleanupMci()
    {
        
for (int i = mciAliases.Count - 1; i >= 0; i--)
        {
            
if (Environment.TickCount - mciTimes[i] > 15000)
            {
                
try { mciSendString("close " + mciAliases[i], null, 0, IntPtr.Zero); 
} 
catch { 
}
                mciAliases.RemoveAt(i); mciTimes.RemoveAt(i);
            
}
        
}
    
}
    /* ==================== 主循环 ==================== */
    /* ==================== 多人模式·准星击杀标记识别（v4.0 新增，比读击杀栏更快更准）====================
     * 原理：多人对战里【我击杀敌人】的那一瞬间，屏幕准星处会出现一个击杀图标：
     *       四段粉红斜杠组成的 X，中心是空的（准星白点在中间）。实测颜色 ≈ RGB(216,120,120)。
     * 为什么更好：
     *   · 位置固定（就在屏幕正中的准星上），只需看 120x120 的一小块 → 采样量只有击杀栏的 1/4，更快
     *   · 与队友/敌人/击杀栏文字完全无关 → 不会把"别人击杀"读成我击杀
     *   · 实测（7 张截图）：击杀瞬间四段臂各 170~193 个粉红像素、中心 0；其余任何画面四臂全是 0
     * 判定：四段臂都 ≥ 阈值 且 中心空洞 ≤ 上限 → 出现上升沿 = 一次击杀
     */
    int killMethod = 0;        // 多人模式：0=准星击杀标记(默认) 1=左侧击杀栏(旧) 2=两者都要
    int brKillMethod = 0;      // 使命战场：★ v9.2 默认改为准星击杀标记（0）——红叉与分辨率无关，纯净版开箱即用；框校准后才需要击杀栏方式
    int markOffX = 0, markOffY = 0;      // 标记框相对屏幕中心的偏移（一般不用动）
    int markW = 120, markH = 120;        // 标记框大小
    int MARK_ARM_MIN = 40;               // 每段臂至少这么多粉红像素（实测击杀瞬间 170~193）
    int MARK_CENTER_MAX = 30;            // 中心空洞最多这么多粉红像素（实测 0）
    int MARK_CONFIRM = 1;                // 连续确认帧数
    int MARK_REARM_MS = 120;             // 标记消失多久后才允许下一次（防同一个标记连响）
    int MARK_MULTI_WINDOW_MS = 5000;     // 距上次击杀多久内算"连杀"（连杀音效窗口）
    Bitmap markBuf; Graphics markG;
    readonly int[] markArmPx = new int[4];
    /* ★ v9.3 战场专属结构特征（多人模式不用，行为零变化）：
       实测真实红叉（用户提供的判定图，661 个红像素）：100% 落在对角线方向、正交方向为 0，
       四臂计数 163/170/155/173（对称比 1.12），中心有白点。
       markDiagPx = 四臂环内【对角线方向】的红像素；markCardPx = 同环内【正交方向】的红像素。 */
    readonly int[] markDiagPx = new int[4];
    int markCardPx = 0;
    int markCenterPx = 0, lastKillAtMs = 0;
    bool markShown = false;
    readonly MpMarkerLatch mpMarkerLatch = new MpMarkerLatch();
    int lastMarkLog = 0, markStateLogAt = 0;
    volatile int playedAtMs = 0;         // v5.5：红叉出声那一刻（TickCount），用来量"出声→界面记账"拖了多久
    /* ★ v5.6 一帧两用：检测线程抓一次外接矩形，红叉与击杀栏各拿自己那一块 */
    Bitmap mergeBuf; Graphics mergeG;
    /* ★ v5.6：检测线程（抓屏+搬帧）和界面线程（扫像素）会碰同一张 Bitmap，
     *   GDI+ 不允许两个线程同时 LockBits 同一张图，所以所有"碰这些图"的地方都套这把锁 */
    readonly object bufLock = new object();
    Rectangle mergeRect = Rectangle.Empty;
    volatile int mergeSeq = 0;           // 抓屏帧号（检测线程写）
    int mergeSeqPublished = 0;           // 已发布的帧号
    int lastFeedSeq = 0;                 // 击杀栏这一侧上次处理到哪一帧
    int lastMergeMs = 0;                 // 这一帧抓屏花了多久
    bool markDirect = false;             // true=这一帧红叉是单独抓的（没走合成帧）
    double markRealMs = 0;               // 检测线程的真实节拍（实测值）
    int markCyclePrev = 0, markCycleCount = 0;
    readonly System.Diagnostics.Stopwatch mergeSw = new System.Diagnostics.Stopwatch();
    readonly System.Diagnostics.Stopwatch markSw = new System.Diagnostics.Stopwatch();

    bool UseMarkerNow() { return (gameMode == 0) ? (killMethod != 1) : true; }

bool UseFeedNow() { return gameMode==0 && killMethod!=0; }

    /* 标记框：以屏幕正中为准（准星就在正中），可整体偏移 */

    Rectangle MarkRect()
    {
        if(gameMode==1)return BattleMarkRect();
        return CalResolve(0,"mark",CalDefaultMarkRect(0));
    }


    /* 扫一帧：填四段臂与中心的粉红像素数，返回是否"看起来就是击杀标记"
     * ★ v5.6：抓屏已由 CaptureShared() 统一做（一帧只抓一次，两个通道共用），这里只做像素统计 */

    bool MarkerScan()
    {
        bool stillVisible,supplemental;
        string detector;
        return MarkerScan(false,out stillVisible,out supplemental,out detector);
    }

    bool MarkerScan(bool checkContinuation,out bool stillVisible,out bool supplemental,out string detector)
    {
        detector=null;
        stillVisible=supplemental=false;
        if(gameMode==1)
        {
            int outside,center;double quality;
            bool found=BattleVision.Marker(markBuf,markArmPx,out outside,out center,out quality);
            Array.Copy(markArmPx,markDiagPx,4);markCardPx=outside;markCenterPx=center;
            return found;
        }

        bool result=MultiplayerVision.MarkerWithEvidence(markBuf,MARK_ARM_MIN,MARK_CENTER_MAX,
            markArmPx,out markCenterPx,checkContinuation,out stillVisible,out detector);
        if(!result && AimSupplementAllowed(Environment.TickCount))
        {
            int[] measured=new int[4];int filteredCenter;
            if(AimMarkerVision.Marker(markBuf,MARK_ARM_MIN,MARK_CENTER_MAX,measured,out filteredCenter))
            {Array.Copy(measured,markArmPx,4);markCenterPx=filteredCenter;result=supplemental=true;detector="瞄准补充分支";}
        }
        Array.Copy(markArmPx,markDiagPx,4);return result;
    }



    /* 手动核对：把当前四段臂的读数写进日志 */
    /* ==================== 判定方式（v4.0）==================== */
    /* 0 = 准星击杀标记（推荐）：只看屏幕正中准星上那个"四段红杠 X"，出现即击杀，快且几乎不误报
     * 1 = 左侧击杀栏（旧方式）：读击杀栏文字颜色
     * 2 = 两者都用：任一命中就响（更不容易漏，但会同时跑两套检测）
     * 每个模式各自记一套（多人 / 使命战场互不影响） */
    void SetKillMethod(int m)
    {
        SetKillMethodFor(gameMode, m);
    }

    /* 按模式设置判定方式（0=准星标记 1=击杀栏 2=两者）——两页各有自己的单选框 */

    void SetKillMethodFor(int mode, int m)
    {
        if(calibrationEditing)return;

        try
        {
            if(mode==1)m=0;
            mode = (mode == 1) ? 1 : 0;
            m = (m < 0 || m > 2) ? 0 : m;
            if (mode == 0) { if (killMethod == m) { UpdateMethodTitle(); return; } killMethod = m; }
            else { if (brKillMethod == m) { UpdateMethodTitle(); return; } brKillMethod = m; }
            if (gameMode == mode)
            {
                mpMarkerLatch.Reset(Environment.TickCount,true); markShown = false; lastKillAtMs = 0;
                goldSlotsPrev = 0; patPrev = 0;
            }
            WriteConfig();
            string how = (m == 0 ? "准星击杀标记（推荐）" : m == 1 ? "左侧击杀栏（旧方式）" : "两者都用");
            Log("✔ 判定方式已改为【" + how + "】（" + (mode == 1 ? "使命战场" : "多人") + "模式" + (gameMode == mode ? "，立即生效" : "；切到该模式时生效") + "）");
            if (m != 1)
            {
                Rectangle mr = MarkRect();
                Log("   会盯着准星处 (" + mr.X + "," + mr.Y + ") " + mr.Width + "x" + mr.Height + " 这一小块；按 Ctrl+Alt+W 能把这个框画出来核对");
            }
            UpdateMethodTitle();
            FlushLog();
        }
        catch (Exception ex) { Log("⚠ 切换判定方式失败: " + ex.Message); }
    }


    void UpdateMethodTitle()
    {
        try
        {
            Control[] g1 = Controls.Find("gDetect", true);
            if (g1.Length > 0)
            {
                string how = (killMethod == 0 ? "准星击杀标记（推荐）" : killMethod == 1 ? "左侧击杀栏（旧方式）" : "两者都用");
                g1[0].Text = "① 击杀判定方式（多人）· 当前：" + how;
            }
            Control[] g2 = Controls.Find("gDetectBr", true);
            if (g2.Length > 0)
            {
                string how2 = "红叉优先，个人淘汰栏兜底";
                g2[0].Text = "① 击杀判定方式（使命战场）· 当前：" + how2;
            }
        }
        catch { }
    }

    void LogMarkerReading(string tag)
    {
        lock (bufLock) { MarkerScan(); }
        Log("[击杀标记" + tag + "] 四臂=" + markArmPx[0] + "/" + markArmPx[1] + "/" + markArmPx[2] + "/" + markArmPx[3]
            + " 中心=" + markCenterPx + "  框=" + MarkRect().X + "," + MarkRect().Y + " " + MarkRect().Width + "x" + MarkRect().Height
            + "  当前屏幕上" + (markShown ? "有" : "没有") + "标记" + "  （判定要求：四臂都≥" + MARK_ARM_MIN + "，中心≤" + MARK_CENTER_MAX + "）");
        FlushLog();
    }

    /* ==================== v5.1 双通道配对（"两者都用"专用）====================
     * 为什么需要：有些击杀（连杀奖励/技能击杀）根本不冒红叉，只出现在击杀栏；
     *   而"两者都用"如果两个通道各自触发，同一次击杀就会响两声（串杀）。
     * 规则（按你的要求）：
     *   · 红叉 + 击杀栏 都出现 → 配成 1 次击杀（只响一声，认红叉这次）
     *   · 只有击杀栏（没红叉）→ 认击杀栏这一次
     *   · 只有红叉（击杀栏没读到）→ 认红叉这一次
     *   · 每一次击杀栏信号和每一次红叉信号一对一配对，绝不重复计数
     * 实现：两个通道各自的信号进"等待队列"；新信号先看对方队列里有没有窗口内的等待者，
     *   有 → 配成同一次击杀（这次不响，因为对方已经响过）；没有 → 响，并把自己放进等待队列。
     */
    int MARK_PAIR_MS = 600;                        // 兼容旧配置（现在用 DUAL_PAIR_MS）
    int DUAL_PAIR_MS = 500;                        // ★ 同一击杀窗口：另一个通道在这段时间内响过 → 不重复响
    int lastMarkFireAt = 0, lastFeedFireAt = 0;    // 两个通道上一次"真的响了"的时刻
    int supMarkCount = 0, supFeedCount = 0;        // 被"同一次击杀"压掉的次数
    int DUAL_COOLDOWN_MS = 150;                    // "两者都用"时的冷却：靠"配对"防重复，不用大冷却挡（否则会漏掉快速连杀）
    readonly List<int> feedWait = new List<int>(); // 等待配对的"击杀栏"信号时刻
    readonly List<int> markWait = new List<int>(); // 等待配对的"红叉"信号时刻
    int sigMarkCount = 0, sigFeedCount = 0, pairCount = 0;

    /* ==================== v5.2 满列换行检测 ====================
     * 问题：击杀栏 3 行全是我的金色名字时，新击杀只是"新行插到最上面、最下面那行被顶掉"，
     *       左侧名字区的金色分布完全不变（还是 GGG）→ 击杀栏通道看不到任何变化。
     *       这时如果连杀奖励击杀又不冒红叉，就彻底没信号（没音效）。
     * 解决：改成看【右侧被杀者红字】——新行插入会让每一行的红字内容整体变化，
     *       于是 3 行里至少 2 行的红字"横向分箱"会明显变化 → 判定为一次新击杀。
     */
    int victimX = 340, victimW = 300;                  // 受害区（右侧被杀者名字，红字）
    const int VICTIM_BINS = 6;
    readonly int[,] victimBin = new int[3, VICTIM_BINS];
    readonly int[,] victimBinPrev = new int[3, VICTIM_BINS];
    int shiftLockUntil = 0, shiftFireCount = 0, lastShiftDiag = 0;
    readonly int[,] victimRef = new int[3, VICTIM_BINS];   // 上一次"认定击杀"时的右侧红字分箱（参考基线）
    bool victimRefValid = false;
    bool shiftDetectEnabled = false;                    // 满列换行检测（红字）：实测实战会误报，默认关闭
    double VICTIM_CHANGE_RATIO = 0.20;                 // 一行红字变化多少算"换了内容"
    int VICTIM_MIN_PX = 60;                              // 红字太少的一行不参与判断

    bool KillSignal(string src, int nowMs, out int pairDelta, out bool cooling)
    {
        pairDelta = 0; cooling = false;
        try
        {
            List<int> mine = (src == "mark") ? markWait : feedWait;
            List<int> other = (src == "mark") ? feedWait : markWait;
            for (int i = other.Count - 1; i >= 0; i--) if (nowMs - other[i] > MARK_PAIR_MS) other.RemoveAt(i);
            for (int i = mine.Count - 1; i >= 0; i--) if (nowMs - mine[i] > MARK_PAIR_MS) mine.RemoveAt(i);
            // ① 先看对方通道有没有"窗口内等待配对"的信号：有 = 判定为同一次击杀，这次不响
            if (other.Count > 0)
            {
                int t0 = other[0]; other.RemoveAt(0);      // 先进先出，保证"每一次对每一次"
                pairDelta = nowMs - t0;
                pairCount++;
                return false;
            }
            // ② 没有配对：这是一个独立信号（只有红叉 / 只有击杀栏），再看冷却允不允许响
            int cdUse = (UseMarkerNow() && UseFeedNow()) ? DUAL_COOLDOWN_MS : TRIGGER_CD;
            if (lastTrigger != 0 && nowMs - lastTrigger < cdUse) { cooling = true; return false; }
            mine.Add(nowMs);                               // 响了，进队列等对方通道来配对
            return true;
        }
        catch { return true; }
    }

    string PairStateText()
    {
        return "红叉信号=" + sigMarkCount + " 次（响 " + (sigMarkCount - supMarkCount) + "）  击杀栏信号=" + sigFeedCount + " 次（响 " + (sigFeedCount - supFeedCount) + "）  同一次击杀压掉 " + (supMarkCount + supFeedCount) + " 次  →  共判定击杀 " + killCount + " 次";
    }
    /* 每 5 秒写一次状态（两种判定方式各写各的）+ 定期刷盘，保证日志不丢 */
    void StatusTick()
    {
        // 先把"这一帧花了多久"统计下来（放这里，两种判定方式都能统计到；以前写在 OnTick 尾部，
        // 标记方式提前 return 时统计不到，日志里的"耗时"会一直显示 0.0ms）
        frameMsSum += (DateTime.Now - tickStart).TotalMilliseconds;
        frameMsCount++;
        if (frameMsCount >= 25) { lastAvgMs = frameMsSum / frameMsCount; frameMsSum = 0; frameMsCount = 0; }
        if ((DateTime.Now - lastLogFlush).TotalSeconds < 5) return;
        // ★ v5.1 "两者都用"时，状态行带上配对统计，方便核对有没有串杀
        if (UseMarkerNow() && UseFeedNow()) Log("双通道统计：" + PairStateText() + "（配对窗口 " + MARK_PAIR_MS + "ms）    " + BgmStateText());
        if (UseFeedNow())
        {
            Log("状态 槽位=" + slotDesc + " 金槽数=" + goldSlotsPrev + "(峰值" + maxGoldSlots + ") A=" + triggerBySignal
                + " 击杀=" + killCount + " 耗时=" + lastAvgMs.ToString("0.0") + "ms（抓屏 " + lastCapMs + " + 扫描 " + lastScanMs + " + 自诊断 " + lastDiagMs + "）");
            Log("      金=" + slotGoldPx[0] + "/" + slotGoldPx[1] + "/" + slotGoldPx[2]
                + " 行首金=" + slotLeftGoldPx[0] + "/" + slotLeftGoldPx[1] + "/" + slotLeftGoldPx[2]
                + " 金色x范围=" + XRange(0) + " " + XRange(1) + " " + XRange(2)
                + " 红=" + slotRedPx[0] + "/" + slotRedPx[1] + "/" + slotRedPx[2] + " 有效行数=" + slotCount);
        }
        else
        {
            Rectangle mr = MarkRect();
            Log("[标记] 四臂=" + markArmPx[0] + "/" + markArmPx[1] + "/" + markArmPx[2] + "/" + markArmPx[3]
                + " 中心=" + markCenterPx + "  屏幕上" + (markShown ? "有击杀标记 ★" : "没有标记")
                + "  框=(" + mr.X + "," + mr.Y + ") " + mr.Width + "x" + mr.Height
                + "  击杀=" + killCount + " 耗时=" + lastAvgMs.ToString("0.0") + "ms");
        }
        FlushLog();
    }

    void OnTick(object sender, EventArgs e)
    {
        DrainUltInputDiagnostics();
        if(gameMode==0 && (!enabled || !MultiplayerAllowed())){UpdateUI();return;}
        frameCount++;
        DateTime t0 = DateTime.Now;
        tickStart = t0;
        
if (frameCount % 50 == 0) CleanupMci();
        
if (playTest)
        {
            
if (frameCount <= 30 && frameCount % 10 == 0) PlaySoundFile(killSound);
            
if (frameCount > 42) { FlushLog(); Quit(); return; 
}
        
}
        
try
        {
            bool useFeed = gameMode!=1 && UseFeedNow();
            bool useMark = UseMarkerNow();
            if (useFeed)
            {
                // ★ v5.6：不再自己抓屏（抓屏由检测线程统一做，一帧只抓一次），
                //   这里只认"检测线程有没有抓到新的一帧"；同一帧绝不重复算（不然确认帧数会被灌水）
                if (mergeSeq == lastFeedSeq) { UpdateUI(); StatusTick(); return; }
                lastFeedSeq = mergeSeq;
                tickSw.Restart();
                lock (bufLock) { CountSlots(feedBuf, out meanFeed); }
                // ★ v6.8.2 独占全屏游戏的经典坑：抓屏抓到的是全黑。
                //   这里每 30 秒检查一次，是全黑就写清楚原因和解决办法（否则你会以为"程序坏了"）。
                if (meanFeed < 2 && useFeed && Environment.TickCount - blackWarnAt > 30000)
                {
                    blackWarnAt = Environment.TickCount;
                    Log("⚠ 抓到的画面是全黑的（击杀栏区域平均亮度 " + meanFeed.ToString("0.0") + "）——"
                        + "这是【独占全屏】游戏的常见现象：DirectX 独占输出时别的程序抓不到画面。"
                        + "解决办法（任选）：① 游戏设置里把显示模式改成【窗口全屏 / 无边窗口 / Borderless】；"
                        + "② 或者关掉游戏的【全屏优化】（右键游戏exe→属性→兼容性→勾选【禁用全屏优化】）。"
                        + "改完这里立刻就会正常（日志里【亮度】会变成几十）。");
                }
                long _c2 = tickSw.ElapsedMilliseconds; tickSw.Restart();
                lastCapMs = MARK_SAMPLE_MS; lastScanMs = (int)_c2;
                DiagScan();
                lastDiagMs = (int)tickSw.ElapsedMilliseconds;
            }
            // ★ v7.3 破甲(IconTick) / 图标2(Icon2Tick) 已经搬到【独立扫描线程】StartIconTimer，
            //   不再在界面线程里排队（界面一忙就漏扫 = 破甲又慢又不稳）。多人模式本来就不跑这两个，无影响。
            DeathReplayTick();   // ★ v7.0 阵亡回放死亡判定（仅多人模式；内部 200ms 节流+命中确认）
            // ★ v5.6：三杀 BGM 开播 1.5 秒后自查一次，确认音乐真的在响
            if (bgmCheckAt != 0 && Environment.TickCount >= bgmCheckAt)
            {
                bgmCheckAt = 0;
                try
                {
                    double pos = (bgmPlayer != null) ? bgmPlayer.Position.TotalSeconds : 0;
                    if (pos > 0.2) Log("✔ 三杀 BGM 确在播放：已播 " + pos.ToString("0.0") + " 秒  有音频=" + bgmPlayer.HasAudio + "  音量=" + bgmVol + "%");
                    else Log("⚠ 三杀 BGM 好像没响（位置=" + pos.ToString("0.0") + "s）——检查文件格式/音量/默认播放设备");
                    FlushLog();
                }
                catch { }
            }
            // 红叉已改由 markerTimer 独立快节拍处理（见 StartMarkerTimer），这里不再跑，避免互相拖慢
            if (wpfMusicCheckAt != 0 && Environment.TickCount >= wpfMusicCheckAt)
            {
                wpfMusicCheckAt = 0;
                try
                {
                    if (wpfMusic != null && wpfMusic.Position.TotalSeconds > 0.2)
                        Log("✔ 音乐确在播放：已播 " + wpfMusic.Position.TotalSeconds.ToString("0.0") + " 秒  有音频=" + wpfMusic.HasAudio);
                    else
                        Log("⚠ 音乐似乎没播放（位置=" + (wpfMusic == null ? "无播放器" : wpfMusic.Position.TotalSeconds.ToString("0.0")) + "s）——检查文件格式/音量/默认播放设备");
                    FlushLog();
                }
                catch { }
            }
            /* ★ v9.1 音效(MP3)自检：播完 1.5 秒看位置——动过=真响了；没动=WPF没播出来，自动改 MCI 再播 */
            if (wpfSfxCheckAt != 0 && Environment.TickCount >= wpfSfxCheckAt)
            {
                wpfSfxCheckAt = 0;
                try
                {
                    double posMs = (wpfSfx != null) ? wpfSfx.Position.TotalMilliseconds : -1;
                    if (posMs > 50)
                        Log("✔ 音效确在播放：" + (wpfSfxCheckLabel.Length > 0 ? wpfSfxCheckLabel : "MP3音效") + "  位置=" + posMs.ToString("0") + "ms  有音频=" + wpfSfx.HasAudio);
                    else
                    {
                        Log("⚠ 音效(WPF)好像没响（位置=" + posMs.ToString("0") + "ms）→ 自动改用 MCI 兜底再播一次");
                        PlayWithMci(wpfSfxLastFile, wpfSfxCheckLabel);
                    }
                    FlushLog();
                }
                catch { }
            }
            
if (!enabled) { UpdateUI(); StatusTick(); return;
}
if (!useFeed) { UpdateUI(); StatusTick(); return;
}   // 用准星击杀标记判定时，不跑击杀栏那套逻辑（更省 CPU，也没有它的延迟）
            // ===== 槽位状态更新 =====
            //  进入：连续 ENTER_CONFIRM 帧达标（防淡入抖动）
            //  离开：立刻生效（EXIT_CONFIRM 帧，默认 2）——如果离开也拖很久，
            //        "我这条金色行消失+新一行金色出现"会被算成金槽数增加而误触发
            int goldSlotsNow = 0;
            
bool riseArmed = false;
          // 本帧是否有"已武装的槽位由非金变金"= 真的新出现一行金色
            int riseSlotRaw = -1;   // 是哪一个槽位新变金（用来区分"顶部新出现我的击杀"和"我的旧行被顶下去"）
            armFrames = Math.Max(2, ARM_MS / Math.Max(10, SAMPLE_MS));
            
for (int i = 0; i < slotCount; i++)
            {
                
bool occupied = (slotGoldPx[i] + slotBluePx[i] + slotRedPx[i]) >= 100;
                slotOccupied[i] = occupied;
                
bool nowGold = slotGold[i];
                
if (slotGold[i])
                {
                    
if (slotGoldPx[i] < GOLD_EXIT || slotLeftGoldPx[i] < LEFT_GOLD_EXIT)
                    {
                        
if (++slotExitFrames[i] >= EXIT_CONFIRM) { nowGold = false; slotExitFrames[i] = 0; slotEnterFrames[i] = 0; 
}
                    
}
                    
else slotExitFrames[i] = 0;
                
}
                
else
                {
                    
if (slotGoldPx[i] >= GOLD_ENTER && slotLeftGoldPx[i] >= LEFT_GOLD_ENTER)
                    {
                        
if (++slotEnterFrames[i] >= ENTER_CONFIRM) { nowGold = true; slotExitFrames[i] = 0; 
}
                    
}
                    
else slotEnterFrames[i] = 0;
                
}
                // 上升沿：该槽位之前连续"非金"的时间够长（武装）才算一条新行，防止闪烁重复触发
                if (nowGold && !slotGold[i] && slotNonGoldFrames[i] >= armFrames) { riseArmed = true; riseSlotRaw = i; }
                slotGold[i] = nowGold;
                
if (slotGold[i]) slotNonGoldFrames[i] = 0; 
else slotNonGoldFrames[i]++;
                
if (slotGold[i]) goldSlotsNow++;
            
}
            
if (goldSlotsNow > maxGoldSlots) maxGoldSlots = goldSlotsNow;
            
// ===== ★ v6.9.3 主控被击杀的识别（管三杀 BGM + 终极技能音频 + 人头清零）=====
            // 我杀人 → 我的名字(金色)在行首；我被杀 → 我的名字在右边、行首是敌人的红字。
            // 所以"这一行有金色、但行首几乎没有金色、而且有红字" = 这一行是我被打死。
            // ★ 关键修复③（v6.9.4 你说的）：你被击杀时，【你的金色名字在框的最右边】、
            //   敌人的红名在【最左边】；你击杀别人时正好相反（金在左、红在右）。
            //   以前只判断"整行有金≥250 + 行首金很少 + 整行有红≥100"—— 太松了：
            //   队友击杀那一行如果有金色字（分数/连杀提示）又有红名，就会被误判成"你死了"（这就是"没死也断BGM"）。
            //   现在改成精确的镜像条件：左半必须有红（敌人名）+ 右半必须有金（你的名字）+ 行首不能有金。
            // ★ v7.0 死亡判定默认改用【阵亡回放识别】(DeathReplayTick)；这段旧的击杀栏推断默认关闭，
            //   想两层保险就在 config.ini 里 击杀栏死亡判定=1。战场模式不受影响（gameMode==1 根本不走这里）。
            if (gameMode == 0 && killbarDeathEnabled)
            {
                int vSlot = -1;
                for (int vi = 0; vi < slotCount; vi++)
                    if (slotRightGoldPx[vi] >= deathRightGoldMin && slotLeftGoldPx[vi] < LEFT_GOLD_ENTER && slotLeftRedPx[vi] >= deathRedMin) { vSlot = vi; break; }
                if (vSlot >= 0)
                {
                    int fp = slotRedPx[vSlot];                                  // 指纹：不同敌人名字的红字分布不同
                    for (int b = 0; b < VICTIM_BINS; b++) fp = fp * 31 + victimBin[vSlot, b];
                    if (fp != lastVictimFp)
                    {
                        lastVictimFp = fp;
                        OnMyDeath("击杀栏有一行是【我的名字在右边】：右半金=" + slotRightGoldPx[vSlot] + "px（要≥" + deathRightGoldMin + "） 左半红=" + slotLeftRedPx[vSlot]
                                  + "px（要≥" + deathRedMin + "） 行首金=" + slotLeftGoldPx[vSlot] + "px（要<" + LEFT_GOLD_ENTER + "）"
                                  + " 金色x=" + (slotGoldMinX[vSlot] == int.MaxValue ? "无" : slotGoldMinX[vSlot] + "-" + slotGoldMaxX[vSlot]));
                        SaveFeedRowShot(vSlot, "死亡判定");   // ★ v6.9.4 每次判定成功都存一张那一行的截图（万一以后又误停，看这张图就知道它认的是什么）
                    }
                    deathNearMissAt = 0;
                }
                else
                {
                    lastVictimFp = 0;
                    // ★ v6.9.3 差一点就被当成死亡的那一行也记下来（5 秒最多一行）+ 顺便存一张那一行的截图 ——
                    //   万一真实死亡行的数字和阈值对不上，我照截图和数字调，不用再猜。
                    if (Environment.TickCount - deathNearMissAt > 5000)
                    {
                        int best = -1, bestScore = 0;
                        for (int vi = 0; vi < slotCount; vi++)
                        {
                            bool likeDeath = (slotLeftRedPx[vi] >= deathRedMin / 3 && (slotRightGoldPx[vi] >= deathRightGoldMin / 3 || slotGoldPx[vi] >= GOLD_ENTER / 3));
                            int sc = Math.Min(slotRightGoldPx[vi] * 100 / Math.Max(1, deathRightGoldMin), 100) + Math.Min(slotLeftRedPx[vi] * 100 / Math.Max(1, deathRedMin), 100);
                            if (likeDeath && sc > bestScore) { bestScore = sc; best = vi; }
                        }
                        if (best >= 0)
                        {
                            deathNearMissAt = Environment.TickCount;
                            Log("❓ 死亡判定差一点（第" + (best + 1) + "行：右半金=" + slotRightGoldPx[best] + "px（要≥" + deathRightGoldMin + "） 左半红=" + slotLeftRedPx[best]
                                + "px（要≥" + deathRedMin + "） 行首金=" + slotLeftGoldPx[best] + "px（要<" + LEFT_GOLD_ENTER + "） 金色x="
                                + (slotGoldMinX[best] == int.MaxValue ? "无" : slotGoldMinX[best] + "-" + slotGoldMaxX[best])
                                + "）→ 这次没算死亡。如果你确实死了，把这一行发我，我照真实数字调阈值。");
                            SaveFeedRowShot(best, "死亡候选");
                        }
                    }
                    // ★ v6.9.5 再补一层"松阈值疑似死亡"记录（只写日志、绝不去停 BGM）：
                    //   目的是把"真实死亡行长什么样"抓下来 —— 只要它有一点像（右边有金、行首没金、有红字），
                    //   就算严格阈值没通过，也会留一行证据给我。零风险，不影响你的听感。
                    if (Environment.TickCount - deathLooseLogAt > 4000)
                    {
                        int lb = -1, lbScore = 0;
                        for (int vi = 0; vi < slotCount; vi++)
                        {
                            bool loose = (slotGoldPx[vi] >= 40 && slotLeftGoldPx[vi] < LEFT_GOLD_ENTER && slotRedPx[vi] >= 30);
                            int sc2 = slotGoldPx[vi] + slotRedPx[vi] * 2 + (slotRightGoldPx[vi] >= deathRightGoldMin ? 500 : 0);
                            if (loose && sc2 > lbScore) { lbScore = sc2; lb = vi; }
                        }
                        if (lb >= 0)
                        {
                            deathLooseLogAt = Environment.TickCount;
                            Log("🔍 疑似死亡行（松阈值，未触发停止）第" + (lb + 1) + "行：金合计=" + slotGoldPx[lb] + "px（右半 " + slotRightGoldPx[lb] + "） 红合计=" + slotRedPx[lb]
                                + "px（左半 " + slotLeftRedPx[lb] + "） 行首金=" + slotLeftGoldPx[lb] + "px 金色x="
                                + (slotGoldMinX[lb] == int.MaxValue ? "无" : slotGoldMinX[lb] + "-" + slotGoldMaxX[lb])
                                + " ｜ 严格阈值：右半金≥" + deathRightGoldMin + " 左半红≥" + deathRedMin + " 行首金<" + LEFT_GOLD_ENTER
                                + "。若这一行确实是你被打死，把这一行发我。");
                            SaveFeedRowShot(lb, "疑似死亡");
                        }
                    }
                }
            }
            
int now = Environment.TickCount;
            
bool warm = frameCount >= 3;
            // 按屏幕真实上下顺序映射：ord[0]=最上面那一行（最新），ord[2]=最下面那一行（最旧）
            int[] ord = { 0, 1, 2 };
            // ★ 只按"启用的槽位"排上下关系：未启用的槽位（例如战场第 3 行）y 值再怪也不会把顶部行搞错
            for (int a = 0; a < slotCount; a++)
                for (int b = a + 1; b < slotCount; b++)
                    if (slotY[ord[b]] < slotY[ord[a]])
                    {
                        int t = ord[a]; ord[a] = ord[b]; ord[b] = t;
                    }
            
int patNow = (slotGold[ord[0]] ? 4 : 0) | (slotGold[ord[1]] ? 2 : 0) | (slotGold[ord[2]] ? 1 : 0);
            // ===== 触发判定 =====
            // 必须同时满足：
            //   ① 有槽位"由非金变金"且该槽位之前已连续非金足够久（=真的新出现一条金色行，不是闪烁）
            //   ② 新的图案里【最上面那一行是金色】——最新一行才是我击杀；若只是我旧的那条被顶下去，顶部就不是金色
            //   ③ 金槽数增加 或 图案整体下移一格（顶部插入）
            //   ④ 顶部那一行"现在真的有一整行金色"（不是滞回残留、不是零散金色小点）★v3.13 新增，专治误响
            bool countUp = goldSlotsNow > goldSlotsPrev;
            
bool patternChanged = (patNow != patPrev);
            
bool rule2 = patternChanged && goldSlotsNow >= goldSlotsPrev && patNow == (((patPrev >> 1) | 4) & 7);
            
bool topGold = (patNow & 4) != 0;
            // ④-a 顶部金像素要够（<GOLD_EXIT 说明那一行金色其实已经没了，只是标记还没清）
            bool topRealGold = slotGoldPx[ord[0]] >= GOLD_EXIT;
            // ④-b 顶部金色要够宽（真实一整行约190px；实测误判那次只有84px的零散金点）
            int topSpan = (slotGoldMaxX[ord[0]] < 0) ? 0 : (slotGoldMaxX[ord[0]] - slotGoldMinX[ord[0]]);
            bool topWide = topSpan >= MIN_GOLD_SPAN;
            // ④-c 若这次"新变金"的不是最上面那行（=我方旧行被整体顶下去的那种图案），
            //      那么最上面那行必须比它下面那些金行更亮（=真的是一条更新、更亮的击杀行）。
            //      否则就是列表在滚动：我的行被顶下去、顶部只是正在滑走的残影 → 不是我击杀。
            bool topRise = riseArmed && (riseSlotRaw == ord[0]);
            int otherGoldMax = 0;
            for (int a2 = 1; a2 < 3; a2++) if (slotGold[ord[a2]] && slotGoldPx[ord[a2]] > otherGoldMax) otherGoldMax = slotGoldPx[ord[a2]];
            bool topBrightForShift = (otherGoldMax <= 0)
                ? (slotGoldPx[ord[0]] >= GOLD_ENTER)
                : (slotGoldPx[ord[0]] >= (int)(otherGoldMax * SHIFT_TOP_RATIO));
            bool shiftOk = topRise || topBrightForShift;
            
bool signal = warm && riseArmed && topGold && topRealGold && topWide && shiftOk && (countUp || rule2);

            // ===== v5.2 满列换行检测：击杀栏 3 行全是我的时的唯一信号 =====
            // 三行都金时新击杀只把旧行顶掉，左侧金色分布不变；改看右侧被杀者红字：
            // 新行插入会让至少两行的红字内容明显变化 → 判定为一次新击杀
            bool fullPrev = (slotCount >= 2 && goldSlotsPrev >= slotCount);
            bool fullNow = (slotCount >= 2 && goldSlotsNow >= slotCount);
            bool shiftFire = false;
            int changedRows = 0;
            if (shiftDetectEnabled && fullPrev && fullNow)
            {
                // 和"上一帧"比：一次插入新行会让 3 行红字同时变化（褪色只会一行一行慢慢变）
                for (int s3 = 0; s3 < slotCount; s3++)
                {
                    int tot3 = 0, dif3 = 0;
                    for (int b3 = 0; b3 < VICTIM_BINS; b3++) { tot3 += victimBin[s3, b3]; dif3 += Math.Abs(victimBin[s3, b3] - victimBinPrev[s3, b3]); }
                    if (tot3 >= VICTIM_MIN_PX && dif3 > tot3 * VICTIM_CHANGE_RATIO) changedRows++;
                }
                if (now - lastShiftDiag >= 700)
                {
                    lastShiftDiag = now;
                    string dbg = "";
                    for (int s4 = 0; s4 < slotCount; s4++)
                    {
                        int t4 = 0, d4 = 0;
                        for (int b4 = 0; b4 < VICTIM_BINS; b4++) { t4 += victimBin[s4, b4]; d4 += Math.Abs(victimBin[s4, b4] - victimBinPrev[s4, b4]); }
                        dbg += "  行" + (s4 + 1) + "红字=" + t4 + " 帧间差=" + d4 + "(" + (t4 > 0 ? (100 * d4 / t4) : 0) + "%)";
                    }
                    Log("[满列诊断] 图案" + ToPat(patPrev) + "→" + ToPat(patNow) + " 金槽" + goldSlotsPrev + "→" + goldSlotsNow + dbg + "  变化行数=" + changedRows + "/" + slotCount + "  锁定=" + (now < shiftLockUntil ? "是" : "否"));
                }
                if (changedRows >= 2 && now >= shiftLockUntil) shiftFire = true;
                // 锁定期间"冻结"上一帧基准，避免变化在锁定期被吃掉；其余情况照常刷新
                if (shiftFire || now >= shiftLockUntil)
                    for (int s3 = 0; s3 < 3; s3++) for (int b3 = 0; b3 < VICTIM_BINS; b3++) victimBinPrev[s3, b3] = victimBin[s3, b3];
            }
            else
            {
                for (int s3 = 0; s3 < 3; s3++) for (int b3 = 0; b3 < VICTIM_BINS; b3++) victimBinPrev[s3, b3] = victimBin[s3, b3];
            }
            
bool fire = signal || shiftFire;
            

            if (fire)   // 冷却判断已移到 KillSignal 里：先配对（同一次击杀不重复响），没配上对才看冷却
            {
                bool fromShift = shiftFire;
                if (fromShift) { shiftLockUntil = now + 450; shiftFireCount++; }   // 换行是"一次事件"，去抖 450ms 防止动画期间重复认
                triggerBySignal++;
                
bool multi = (goldSlotsNow >= 2);   // 同时有2条以上我的击杀 = 连杀
                string why = fromShift ? ("满列换行(红字变化) [" + changedRows + "/" + slotCount + "行]") : (countUp ? ("金槽+" + (goldSlotsNow - goldSlotsPrev)) : "顶部插入(满列顶掉)");
                
string slotInfo = " 金=" + slotGoldPx[0] + "/" + slotGoldPx[1] + "/" + slotGoldPx[2]
                                + " 行首金=" + slotLeftGoldPx[0] + "/" + slotLeftGoldPx[1] + "/" + slotLeftGoldPx[2]
                                + " 图案=" + ToPat(patPrev) + "→" + ToPat(patNow) + " 金色x=" + XRange(0) + XRange(1) + XRange(2);
if(useMark)
                {
                    ScheduleDualFeedFallback(feedBuf,why,slotInfo,now,multi);
                }
                else
                {
bool sameAsMark=PairSuppressed("feed",now);
                sigFeedCount++;
                if (sameAsMark)
                {
                    supFeedCount++;
                    Log("🔗 这次【击杀栏】与 " + (now - lastMarkFireAt) + "ms 前的【红叉】是同一次击杀 → 只算一次，不重复响");
                    FlushLog();
                }
                else
                {
                    lastFeedFireAt = now;
                    lastTrigger = now;
                    Trigger(feedBuf, "击杀栏 " + why + " [" + goldSlotsPrev + "→" + goldSlotsNow + "]" + (multi ? " ★连杀" : "") + slotInfo, now, multi);
                }
                }
            
            }
            
else if (signal)
            {
                
if (now - lastCoolLog >= 1000)
                {
                    lastCoolLog = now;
                    
Log("冷却中忽略信号（" + (countUp ? ("金槽+" + (goldSlotsNow - goldSlotsPrev)) : "顶部插入") + "）");
                
}
            
}
            
else if (warm && riseArmed && topGold && (countUp || rule2) && (!topRealGold || !topWide || !shiftOk))
            {
                // v3.13：图案像"金色行数增加"，但顶部那一行并没有真金色 → 列表滚动（我的行被顶下去），不是我击杀
                if (now - lastCoolLog3 >= 1000)
                {
                    lastCoolLog3 = now;
                    Log("忽略（不是我击杀）：新变金的是" + (riseSlotRaw == ord[0] ? "顶部那一行" : "下面第" + (riseSlotRaw + 1) + "行") + "，而顶部金色=" + slotGoldPx[ord[0]] + "px（跨度=" + topSpan + "px，要求≥" + GOLD_EXIT + "px 且宽≥" + MIN_GOLD_SPAN + "px，且移位型还要求比下面最亮的 " + otherGoldMax + "px 亮）→ 判定为列表滚动/残影，不响");
                }
            }
            else if (warm && riseArmed && !topGold)
            {
                // 记录：有金色行新出现，但最新一行不是金色 → 说明是我旧的那条被顶下去了（不是我击杀）
                if (now - lastCoolLog2 >= 1000) { lastCoolLog2 = now; 
Log("忽略：顶部（最新行）不是金色，判定为『我旧的那条被顶下去』"); 
}
            
}
            // ===== 状态跟踪（排查用，最多 10 条/秒）=====
            if (warm && patternChanged && (now - lastPatLog >= 100))
            {
                lastPatLog = now;
                
Log("[跟踪] 图案 " + ToPat(patPrev) + "→" + ToPat(patNow) +
                    " 金=" + slotGoldPx[0] + "/" + slotGoldPx[1] + "/" + slotGoldPx[2] +
                    " 行首金=" + slotLeftGoldPx[0] + "/" + slotLeftGoldPx[1] + "/" + slotLeftGoldPx[2] +
                    " 进入帧=" + slotEnterFrames[0] + "/" + slotEnterFrames[1] + "/" + slotEnterFrames[2] +
                    " 退出帧=" + slotExitFrames[0] + "/" + slotExitFrames[1] + "/" + slotExitFrames[2] +
                    " 非金帧=" + slotNonGoldFrames[0] + "/" + slotNonGoldFrames[1] + "/" + slotNonGoldFrames[2] +
                    " 上升(已武装)=" + (riseArmed ? "是" : "否") + " 顶部金=" + (topGold ? "是" : "否"));
            
}
            goldSlotsPrev = goldSlotsNow;
            patPrev = patNow;
        
}
        
catch (Exception ex) { 
Log("异常: " + ex.Message); 
}
        UpdateUI();
        
        StatusTick();
        
if (testMode && (DateTime.Now - started).TotalSeconds > 12) { 
Log("测试结束 击杀=" + killCount); FlushLog(); Quit(); 
}
    
}



    
void UpdateUI()
    {
        
if (lblRun == null) return;
        // 界面刷新限速 5 次/秒（原来每帧都刷 = 每秒50次，白耗 CPU 又闪）
        int tn = Environment.TickCount;
        
if (tn - lastUiPaint < 200) return;
        lastUiPaint = tn;
        
try
        {
            string[] names = new string[3];
            
for (int i = 0; i < 3; i++)
            {
                
if (!slotOccupied[i]) names[i] = "空";
                
else if (slotGoldPx[i] >= slotBluePx[i] && slotGoldPx[i] >= slotRedPx[i]) names[i] = "金(我)";
                
else if (slotBluePx[i] >= slotRedPx[i]) names[i] = "蓝(队友)";
                
else names[i] = "红(敌人)";
            
}
            slotDesc = "槽1(最新)=" + names[0] + "  槽2=" + names[1] + "  槽3(最旧)=" + names[2];
            UpdateMpProgressStatus();
            lblRun.Text = (enabled ? "▶ 运行中" : "⏸ 已停止") + "      本次判定击杀：" + killCount + " 次";
            lblSlots.Text = "击杀栏：  " + slotDesc + "     金槽数=" + goldSlotsPrev + "/3";
            lblStat.Text = "槽位金色像素： " + slotGoldPx[0] + " / " + slotGoldPx[1] + " / " + slotGoldPx[2] +
                "    触发=" + triggerBySignal + "    耗时=" + lastAvgMs.ToString("0.0") + "ms/帧" +
                "    亮度=" + meanFeed.ToString("0") + (meanFeed < 2 ? " ⚠截不到画面" : "");
            lblLast.Text = "最近触发：" + lastReason;
            
if (lblIcon != null)
            {
                lblIcon.Text = "图标状态：" + (iconPresent ? "★ 已识别新版破甲" : "未出现") +
                    "   最佳命中率=" + (lastIconScore * 100).ToString("0") + "%" +
                    "   位置=(" + lastIconPosX + "," + lastIconPosY + ")" +
                    "   累计提示=" + iconTriggerCount + " 次   扫描耗时=" + lastIconScanMs.ToString("0.0") + "ms/次";
            
}
            if (lblIcon2 != null)
            {
                lblIcon2.Text = "倒计时状态：" + (gameMode==1 ? (icon2Present ? "已识别「1」" : "等待「1」") : "仅战场生效") +
                    (icon2Present ? "   匹配度=" + lastIcon2Score.ToString("P0") : "") + "   本次播放=" + icon2Count + " 次";
            }
            
if (!string.IsNullOrEmpty(hotkeyFail))
                lblRun.Text = "运行中  ⚠ 部分快捷键被占用：" + hotkeyFail + "（可点界面按钮操作）";
            
            // ★ v6.8 修了一个"看到过期文字"的硬 bug：
            //   以前这两行是  if (overlay != null && overlay.Visible)  if (curPage == 1) UpdateUltLabel();
            //   —— C# 里 if 只管一条语句，于是"刷新终极技能状态行"被绑到了"击杀小状态条是否显示"这个条件上：
            //   只要你没开那个小状态条，终极技能那行字就再也不刷新，你标定完了它还一直写着"还没标定"。
            if (curPage == 1)
            {
                UpdateUltLabel();                     // 终极技能页的状态行（每 200ms 一次）
                UpdateUltPreview();                   // 检测框里的画面预览
            }
            if (overlay != null && overlay.Visible)   // 屏幕上的击杀小状态条（挂了就不刷，绝不再连坐别的）
                overlay.SetText("击杀 " + killCount + " | " + slotDesc + " | " + lastAvgMs.ToString("0") + "ms");
            UpdateBoxOverlay();
        
}
        
catch { 
}
    
}
    
    int knockCount;
    string lastHudKnockTime;

    void KnockSelfTest()
    {
        string detail=lastHudKnockTime;
        ShowToast(String.IsNullOrEmpty(detail)?"本次启动后还没有识别到红底小人。":
            "最近一次识别红底小人："+detail+"，累计 "+knockCount+" 次。");
    }

    /* 手动：把击杀栏每一行都存下来（击倒之后立刻按，最有用） */
    void SaveFeedRowsNow(string why)
    {
        try
        {
            Rectangle cap = GetCaptureRect();
            if (cap.Width < 60) { Log("⚠ 存行图：没找到游戏窗口"); FlushLog(); return; }
            if (!saveDebugImgs) { Log("（调试图片输出已关闭：config.ini 里 保存调试图片=1 打开后再用）"); FlushLog(); ShowToast("（存图功能已关闭：config 里 保存调试图片=1 可打开）"); return; }   // ★ v9.2
            Bitmap b = GetBuf(ref calibBuf, ref calibG, cap.X, cap.Y, cap.Width, cap.Height);
            if (b == null) { Log("⚠ 存行图：抓屏失败"); FlushLog(); return; }
            int n = 0;
            for (int s = 0; s < slotCount && s < 3; s++)
            {
                int yy = Math.Max(0, slotY[s] - cap.Y - 8);
                int hh = Math.Min(b.Height - yy, ROW_H + 16);
                if (hh < 20) continue;
                Bitmap row = null;
                lock (bufLock) { try { row = b.Clone(new Rectangle(0, yy, b.Width, hh), PixelFormat.Format24bppRgb); } catch { } }
                if (row == null) continue;
                Directory.CreateDirectory(outDir);
                string f = Path.Combine(outDir, "倒地行_手动" + why + "_" + DateTime.Now.ToString("HHmmss_fff") + "_行" + (s + 1)
                    + "_" + (slotGold[s] ? "我的击杀" : "非我") + ".png");
                try { row.Save(f, ImageFormat.Png); n++; } catch { }
                row.Dispose();
            }
            Log("📷 已存下击杀栏 " + n + " 行的原图（含上下各 8 像素）→ 输出文件夹里的 倒地行_手动*.png");
            FlushLog();
            ShowToast("📷 已存下击杀栏各行的原图（" + n + " 行）");
        }
        catch (Exception ex) { Log("⚠ 存行图失败: " + ex.Message); FlushLog(); }
    }
void Trigger(Bitmap feedBmp, string reason, int now, bool multi)
    {
        killCount++;
        lastTrigger = now;
        lastReason = reason + " @ " + DateTime.Now.ToString("HH:mm:ss");
        if (gameMode == 0) NoteMyKill(now);        // ★ v5.6：喂给"三杀 BGM"的人头计数
        MpKillCue cue = PlayAcceptedKillCue(multi);
        Log("★★★ 判定击杀 #" + killCount + " [" + reason + "] → 播放音效" + "  [模式=" + (gameMode == 1 ? "使命战场" : "多人") + "  用的音效=" + ShowPath(cue.Path) + "]" + "   （判定到出声 " + (Environment.TickCount - now) + "ms）");
        SaveCropAsync(feedBmp, killCount);
}
    /* ==================== 截图与像素 ==================== */
    /* 缓存 Graphics 对象：原来每次截屏都 new Graphics（固定开销约几毫秒），复用后快很多 */

    Bitmap GetBuf(ref Bitmap buf, ref Graphics g, int x, int y, int w, int h)
    {
        
if (buf == null || buf.Width != w || buf.Height != h)
        {
            
if (g != null) { 
try { g.Dispose(); 
} 
catch (Exception ex) { throw new InvalidOperationException("截图失败，本帧无效",ex); } g = null; 
}
            
if (buf != null) { 
try { buf.Dispose(); 
} 
catch (Exception ex) { throw new InvalidOperationException("截图失败，本帧无效",ex); } 
}
            buf = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            g = Graphics.FromImage(buf);
        
}
        
try { g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy); 
}
        
catch (Exception ex) { throw new InvalidOperationException("截图失败，本帧无效",ex); }
        
return buf;
    
}

    
Bitmap GetBuf(ref Bitmap buf, int x, int y, int w, int h)
    {
        
if (buf == null || buf.Width != w || buf.Height != h)
        {
            
if (buf != null) { 
try { buf.Dispose(); 
} 
catch { 
} 
}
            buf = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        
}
        
try
        {
            
using (Graphics g = Graphics.FromImage(buf))
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        
}
        
catch { 
}
        
return buf;
    
}
    
    /* ★ v6.9.4 存一张"击杀栏某一行的画面"到输出文件夹（给我看真实的行长什么样）。
     *   死亡判定对不上时，这张图 + 日志里的数字能让我一次把阈值调准。 */
    void SaveFeedRowShot(int slot, string tag)
    {
        try
        {
            if (feedBuf == null || slot < 0 || slot >= 3) return;
            int y0 = slotY[slot] - slotY[0];
            int h = Math.Min(ROW_H, Math.Max(1, feedBuf.Height - y0));
            if (y0 < 0 || h <= 0) return;
            Bitmap crop = null;
            lock (bufLock)
            {
                try { crop = feedBuf.Clone(new Rectangle(0, y0, feedBuf.Width, h), PixelFormat.Format24bppRgb); }
                catch { crop = null; }
            }
            if (crop == null) return;
            Directory.CreateDirectory(outDir);
            string f = Path.Combine(outDir, "行照片_" + tag + "_" + DateTime.Now.ToString("HHmmss_fff") + "_行" + (slot + 1)
                + "_右金" + slotRightGoldPx[slot] + "_左红" + slotLeftRedPx[slot] + ".png");
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { if (saveDebugImgs) { crop.Save(f, ImageFormat.Png); Log("📷 已存下这一行的画面：" + f); } crop.Dispose(); }
                catch { }
            });
        }
        catch { }
    }

    void SaveCropAsync(Bitmap feed, int n)
    {
        
Bitmap f = null;
        
try { 
if (feed != null) { lock (bufLock) { f = (Bitmap)feed.Clone(); } }   // 克隆也要加锁：检测线程可能正在往这张图里搬新帧
} 
catch { 
}
        
string ts = DateTime.Now.ToString("HHmmss_fff");
        
int cnt = n;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            
try { 
if (f != null) { if (saveDebugImgs) f.Save(Path.Combine(outDir, "击杀" + cnt + "_" + ts + "_击杀栏.png"), ImageFormat.Png); f.Dispose(); 
} 
}
            
catch { 
}
        
});
    
}
    /* ==================== 自诊断：全屏扫"金色文字行"的真实y位置 ====================     * 每 0.5 秒扫一次全屏（隔点采样），把金色文字行的 y 范围写进日志（行位置变化才记）。     * 用途：万一检测框没对准击杀栏，日志里就有真实位置，照着改 config.ini 即可。     */
    Bitmap diagBuf;
    
string diagSig = "";
    
int diagFrame = 0, diagAt = 0;
unsafe void DiagScan()
    {
        
try
        {
            
            if (diagFrame == 0) { diagFrame = 1; diagAt = Environment.TickCount + 2000; }
            else { if (Environment.TickCount < diagAt) return; diagAt = Environment.TickCount + 2000; }   // ★ v5.6：改成按时间节流（2 秒一次），不再按帧数
            Rectangle sc = Screen.PrimaryScreen.Bounds;
            
int sw = Math.Min(900, sc.Width), sh = sc.Height;   // 击杀栏在左侧，只扫左边 900px（省一半以上开销）
            diagBuf = GetBuf(ref diagBuf, ref diagG, 0, 0, sw, sh);
            
int sx = 4, sy = 3;
            
int rows = sh / sy + 1;
            int[] cnt = new int[rows];
            int[] xa = new int[rows];
            int[] xb = new int[rows];
            
for (int i = 0; i < rows; i++) { xa[i] = int.MaxValue; xb[i] = -1; 
}
            BitmapData bd = diagBuf.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            
try
            {
                byte* p0 = (byte*)bd.Scan0;
                
for (int y = 0; y < sh; y += sy)
                {
                    byte* row = p0 + (long)y * bd.Stride;
                    
int ri = y / sy;
                    
for (int x = 0; x < sw; x += sx)
                    {
                        byte* px = row + x * 3;
                        
int b = px[0], g = px[1], r = px[2];
                        
if (r >= 225 && g >= 195 && b >= 115 && b <= 180 && (r - b) >= 80 && (g - b) >= 55)
                        {
                            cnt[ri]++;
                            
if (x < xa[ri]) xa[ri] = x;
                            
if (x > xb[ri]) xb[ri] = x;
                        
}
                    
}
                
}
            
}
            
finally { diagBuf.UnlockBits(bd); 
}
            StringBuilder sb = new StringBuilder();
            
int y0 = -1, cn = 0, mA = int.MaxValue, mB = -1, gap = 0;
            
for (int i = 0; i <= rows; i++)
            {
                
bool on = (i < rows) && cnt[i] >= 3;
                
if (on)
                {
                    
if (y0 < 0) { y0 = i * sy; cn = 0; mA = int.MaxValue; mB = -1; 
}
                    cn += cnt[i];
                    
if (i < rows) { 
if (xa[i] < mA) mA = xa[i]; 
if (xb[i] > mB) mB = xb[i]; 
}
                    gap = 0;
                
}
                
else if (y0 >= 0)
                {
                    gap++;
                    
if (gap > 1 || i == rows)
                    {
                        
sb.Append("y").Append(y0).Append('-').Append((i - gap) * sy)
                          .Append("(x").Append(mA).Append('-').Append(mB).Append(",金").Append(cn).Append(") ");
                        y0 = -1;
                    
}
                
}
            
}
            
string sig = sb.ToString();
            
if (sig != diagSig)
            {
                diagSig = sig;
                
Log("[诊断] 全屏金色文字行: " + (sig.Length == 0 ? "(无)" : sig.Trim()) +
                    "  当前框: 行1Y=" + slotY[0] + " 行2Y=" + slotY[1] + " 行3Y=" + slotY[2] + " 行高=" + ROW_H);
                FlushLog();
            
}
        
}
        
catch { 
}
    
}
    /* ---- 找到游戏窗口的客户区，只截这块（游戏图标只可能画在游戏窗口里）---- */
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);
    
[DllImport("user32.dll")] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    
[DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    
[DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    
[DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    
delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    
[StructLayout(LayoutKind.Sequential)] struct RECT { 
public int Left, Top, Right, Bottom; 
}
    
[StructLayout(LayoutKind.Sequential)] struct POINT { 
public int X, Y; 
}
    
Rectangle gameRect = Rectangle.Empty;
    
int gameRectChecked = -99999;
    
string lastCaptureSource = "";
    
Rectangle GetCaptureRect()
    {
        
int now = Environment.TickCount;
        
if (now - gameRectChecked > 5000)
        {
            gameRectChecked = now;
            gameRect = Rectangle.Empty;
            
try
            {
                IntPtr best = IntPtr.Zero; 
int bestArea = 0;
                EnumProc cb = delegate (IntPtr h, IntPtr l)
                {
                    
try
                    {
                        
if (!IsWindowVisible(h)) return true;
                        StringBuilder sb = new StringBuilder(128);
                        GetClassName(h, sb, 128);
                        
string cls = sb.ToString();
                        // CODM(使命召唤手游)窗口类 = UnityWndClass
                        if (cls.IndexOf("UnityWndClass", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            RECT r; GetClientRect(h, out r);
                            
int area = (r.Right - r.Left) * (r.Bottom - r.Top);
                            
if (area > bestArea) { bestArea = area; best = h; 
}
                        
}
                    
}
                    
catch { 
}
                    
return true;
                
};
                EnumWindows(cb, IntPtr.Zero);
                
if (best != IntPtr.Zero)
                {
                    RECT r; GetClientRect(best, out r);
                    POINT p = new POINT(); p.X = 0; p.Y = 0;
                    ClientToScreen(best, ref p);
                    
int w = r.Right - r.Left, h = r.Bottom - r.Top;
                    
if (w >= 640 && h >= 480) gameRect = new Rectangle(p.X, p.Y, w, h);
                
}
            
}
            
catch { 
}
        
}
        
if (gameRect.Width >= 640 && gameRect.Height >= 480)
        {
            
if (lastCaptureSource != "窗口")
            {
                lastCaptureSource = "窗口";
                
Log("[图标] 已定位游戏窗口：(" + gameRect.X + "," + gameRect.Y + ") " + gameRect.Width + "x" + gameRect.Height + "，只扫这块以省性能");
                FlushLog();
            
}
            
return gameRect;
        
}
        
if (lastCaptureSource != "全屏")
        {
            lastCaptureSource = "全屏";
            
Log("[图标] 未找到游戏窗口，改为全屏扫描");
            FlushLog();
        
}
        
return Screen.PrimaryScreen.Bounds;
    
}
    
    /* 播放图标2音乐：先停掉上一首，避免叠响 */
    /* 暂停 / 继续 图标2音乐（快捷键 Ctrl+Alt+P、界面按钮、托盘菜单都能用） */
    bool icon2MusicPaused = false;
    void ToggleIcon2Music()
    {
        try
        {
            if (wpfMusic == null) { Log("图标2音乐：还没播放过（无播放器）"); FlushLog(); return; }
            if (icon2MusicPaused)
            {
                wpfMusic.Play();
                icon2MusicPaused = false;
                Log("▶ 图标2音乐：继续播放");
            }
            else
            {
                wpfMusic.Pause();
                icon2MusicPaused = true;
                Log("⏸ 图标2音乐：已暂停（再按一次继续）");
            }
            FlushLog();
        }
        catch (Exception ex) { Log("图标2音乐暂停/继续失败: " + ex.Message); }
    }

    void PlayIcon2Music()
    {
        // ★ v7.3 图标2音乐用的是 WPF 播放器（有线程归属），所以统一回到界面线程去播：
        //   现在图标扫描搬到独立线程了，这条必须留着，否则会"跨线程访问"播不出声（和以前终极技能音频那个坑一样）。
        int generation=System.Threading.Interlocked.CompareExchange(ref icon2AudioGeneration,0,0);
        OnUi(delegate ()
        {
            if(generation!=icon2AudioGeneration)return;
            try
            {
                if (!string.IsNullOrEmpty(icon2Alias))
                {
                    try { mciSendString("stop " + icon2Alias, null, 0, IntPtr.Zero); } catch { }
                    try { mciSendString("close " + icon2Alias, null, 0, IntPtr.Zero); } catch { }
                    icon2Alias = "";
                }
                if (!soundEnabled) { Log("（启用声音=0，跳过图标2音乐）"); return; }
                if (string.IsNullOrEmpty(icon2Sound)) { Log("⚠ 没有设置图标2音乐，本次不播放"); return; }
                if (!File.Exists(icon2Sound)) { Log("⚠ 图标2音乐文件不存在: " + icon2Sound); return; }
                PlayWithWpf(icon2Sound, "图标2音乐", true, icon2Vol);
                FlushLog();
            }
            catch (Exception ex) { Log("图标2音乐播放失败: " + ex.Message); }
        });
    }

    void Icon2Tick()
    {
        if(!icon2Enabled || !BattleAllowed())
        {
            countdownClock.Reset();icon2Present=false;return;
        }

        int generation=System.Threading.Volatile.Read(ref icon2AudioGeneration);
        long now=countdownTime.ElapsedMilliseconds;
        int scheduledGeneration;long elapsed;
        if(countdownClock.TakeDue(now,out scheduledGeneration,out elapsed) && scheduledGeneration==generation)
        {
            icon2Count++;
            Log("[战场开局] 部署倒数「1」首次识别后 "+elapsed+"ms，发出 BGM 播放请求 #"+icon2Count);
            PlayAutomaticIcon2Music(scheduledGeneration);
        }
        if(now-lastCountdownScan<CountdownScanMs)return;
        lastCountdownScan=now;

        Rectangle bounds=CalBounds(1),area=CalIcon2Rect();
        if(area.Width<32 || area.Height<32 || !bounds.Contains(area) || !SystemInformation.VirtualScreen.Contains(area))
        {
            icon2Present=false;return;
        }
        Bitmap frame=GetBuf(ref icon2Buf,ref icon2G,area.X,area.Y,area.Width,area.Height);
        long capturedAt=countdownTime.ElapsedMilliseconds;
        Rectangle digit;double score;
        bool hit=countdownDetector.Find(frame,bounds.Size,new Point(area.X-bounds.X,area.Y-bounds.Y),out digit,out score);
        if(generation!=System.Threading.Volatile.Read(ref icon2AudioGeneration))return;
        icon2Present=hit;lastIcon2Score=score;
        if(countdownClock.Observe(hit,capturedAt,generation,ICON2_MIN_GAP_MS))
        {
            digit.Offset(area.Location);
            Log("[战场开局] 确认部署倒数「1」，匹配度="+score.ToString("P0")+" 位置=("+digit.X+","+digit.Y+")，从首次识别起计时 "+BattleCountdownClock.DelayMs+"ms。");
        }
    }


    /* ==================== ★ v7.0 阵亡回放死亡判定（仅多人模式）====================
     * 你被击杀后游戏进入阵亡回放，左上角固定出现四个白色大字「阵亡回放」。
     * 模板 = 从你的实测截图裁下来的标题（阵亡回放模板.png，360x110）。
     * 匹配只看"模板里白色笔画的位置"在当前画面是不是白色，完全不看背景 ——
     * 雾天/白云/亮墙都凑不出这个字形，不会误判（和图标2识别同一套思路）。
     * 命中（连续 DEATH_REPLAY_CONFIRM 次）→ 从"没有"变"出现"的边沿 → 走 OnMyDeath()：
     *   停三杀 BGM、停终极技能音频、这一条命人头清零（这些全都是多人专属，战场不受影响）。 */
    /* 白色判定用 248（不是 225）：实测「阵亡回放」标题是 UI 纯白（均值 252~253，三张不同地图截图一致），
     * 而雾天/白云这类亮背景只有 ~238 —— 阈值 225 时纯白雾会被当成笔画（负例实测 89.6% 误命中），
     * 248 时真标题每张仍有 7300~7900 个笔画点、亮背景只剩零星 3300 个不成字形的噪点。 */
    static bool IsDeathWhite(int r, int g, int b) { return r >= 248 && g >= 248 && b >= 248; }

    void LoadDeathReplayTemplate()
    {
        deathReady = false;
        try
        {
            string p = deathReplayTemplateFile;
            if (!Path.IsPathRooted(p)) p = Path.Combine(Application.StartupPath, p);
            if (!File.Exists(p))
            {
                Log("⚠ 阵亡回放模板不存在: " + p + "（阵亡回放死亡判定已停用。想用旧判定：config.ini 里 击杀栏死亡判定=1）");
                return;
            }
            using (Bitmap t = LoadPngNoLock(p))      // 不锁文件，以后随时可以换模板
            {
                deathTplW = t.Width; deathTplH = t.Height;
                List<int> xs = new List<int>(), ys = new List<int>();
                deathMarkPx = 0;
                for (int y = 0; y < t.Height; y++)
                    for (int x = 0; x < t.Width; x++)
                    {
                        Color c = t.GetPixel(x, y);
                        if (IsDeathWhite(c.R, c.G, c.B))
                        {
                            deathMarkPx++;
                            if (deathMarkPx % 4 == 0) { xs.Add(x); ys.Add(y); }   // 8000+ 白点取 1/4 ≈ 2000 个采样点
                        }
                    }
                deathPtX = xs.ToArray(); deathPtY = ys.ToArray();
                BuildDeathNegative(t);
                deathReady = deathPtX.Length >= 100;
                Log("阵亡回放模板已载入: " + Path.GetFileName(p) + "  " + deathTplW + "x" + deathTplH +
                    "  白色笔画=" + deathMarkPx + "  匹配采样点=" + deathPtX.Length +
                    (deathReady ? "" : "  ⚠采样点太少，阵亡回放死亡判定已停用"));
            }
        }
        catch (Exception ex) { Log("⚠ 阵亡回放模板载入失败: " + ex.Message); }
    }


    /* 扫一次检测框：模板笔画点对齐匹配（标题位置固定，只做 ±8px 平移搜索，不需要全图滑动）。
     * 返回最佳命中率 0~1。 */

    unsafe double DeathReplayScanOnce()
    {
        lastDeathScore=0;
        if(!deathReady || !MultiplayerAllowed())return 0;
        using(Bitmap image=CaptureReference(CalDeathRect(),deathTplW,deathTplH,ref deathReplayBuf,ref deathReplayG))
        {
            lastDeathScore=ScoreDeathTitle(image);
            if(lastDeathScore>=DEATH_REPLAY_MIN)aimLiveHudAt=0;
            else if(AimHudVision.Live(image))aimLiveHudAt=Environment.TickCount;
        }
        return lastDeathScore;
    }


    /* 主循环调用（OnTick）：多人模式专用；200ms 节流；命中→边沿触发→OnMyDeath */

    void DeathReplayTick()
    {
        if (gameMode != 0) { if (deathPresent) deathPresent = false; return; }   // 只多人模式，战场完全不参与
        if (!enabled || !deathReplayEnabled || !deathReady || !MultiplayerAllowed()) { deathHitStreak=0;deathPresent=false;return; }
        int now = Environment.TickCount;
        if (now - lastDeathScan < DEATH_REPLAY_SCAN_MS) return;
        lastDeathScan = now;
        double score = 0;
        try { score = DeathReplayScanOnce(); }
        catch (Exception ex) { deathHitStreak=0;deathPresent=false;Log("[阵亡回放] 异常: " + ex.Message); return; }
        // 没命中但分数有点高时，节流写一行（调阈值用；3 秒最多一行）
        if (!deathPresent && score > 0.20 && now - lastDeathScoreLog >= 3000)
        {
            lastDeathScoreLog = now;
            Log("[阵亡回放] 未命中: 最佳笔画=" + (score * 100).ToString("0.0") + "%（要求 " + (DEATH_REPLAY_MIN * 100).ToString("0") + "%）");
        }
        if (score >= DEATH_REPLAY_MIN) deathHitStreak++; else deathHitStreak = 0;
        bool present = deathHitStreak >= Math.Max(1, DEATH_REPLAY_CONFIRM);
        if (present && !deathPresent)
        {
            deathPresent = true;
            if (now - lastDeathReplayAt >= DEATH_REPLAY_GAP)
            {
                lastDeathReplayAt = now;
                SaveDeathReplayShot();
                Log("☠ 检测到【阵亡回放】画面（左上角标题笔画命中 " + (score * 100).ToString("0.0")
                    + "% ≥ " + (DEATH_REPLAY_MIN * 100).ToString("0") + "%，连续 " + deathHitStreak + " 帧）→ 判定你被打死了");
                FlushLog();
                OnMyDeath("阵亡回放画面：标题「阵亡回放」笔画命中 " + (score * 100).ToString("0.0") + "%");
            }
        }
        else if (!present && deathPresent) deathPresent = false;   // 回放结束（复活）→ 解除，等下一次死亡
    }



    /* 存一张命中时的检测框画面（放大3倍）到输出文件夹，以后调阈值/排查用 */
    void SaveDeathReplayShot()
    {
        try
        {
            if (deathReplayBuf == null) return;
            Directory.CreateDirectory(outDir);
            Bitmap big = new Bitmap(deathReplayW * 3, deathReplayH * 3, PixelFormat.Format24bppRgb);
            using (Graphics g2 = Graphics.FromImage(big))
            {
                g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g2.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g2.DrawImage(deathReplayBuf, 0, 0, deathReplayW * 3, deathReplayH * 3);
            }
            string f = Path.Combine(outDir, "阵亡回放命中_" + DateTime.Now.ToString("HHmmss") + ".png");
            if (saveDebugImgs) big.Save(f, System.Drawing.Imaging.ImageFormat.Png);
            big.Dispose();
            if (saveDebugImgs) Log("📷 已存下命中时的画面: " + f);
        }
        catch { }
    }


    /* 战场开局 BGM 独立扫描线程
     *   问题（你反馈的"战场破甲触发极其不稳定、延迟大"）：破甲扫描(IconTick) 和图标2扫描(Icon2Tick)
     *   以前都在【界面线程】的定时器里跑，排在同一队里 —— 而界面线程还要处理击杀栏、诊断扫描、
     *   界面刷新等等；更糟的是它们各自每 2.5 秒还要做一次【全屏扫描】（几万个采样点），
     *   那一下会把界面线程占住几十~几百毫秒 → 破甲的 80ms 快扫被打乱，于是"又慢又不稳"。
     *   现在把这两个扫描单独放一条线程：判定逻辑、节流参数（快扫 80ms / 全屏 2500ms）、
     *   命中阈值、最小间隔 —— 全部保持原样，只是不再和界面抢时间。
     *   多人模式完全不受影响（这两个扫描本来就只在使命战场跑）。 */
    System.Threading.Thread iconThread; volatile bool iconThreadRun = false;
    long iconScanSum2 = 0, iconLoopSum = 0; int iconScanN = 0, iconScanMax = 0, iconLoopN = 0, iconLoopMax = 0;
    int iconStatAt = 0, iconErrLogAt = 0;
    /* ==================== ★ v7.7 微调键的"状态查询"通道（第三条路，独占全屏里最靠得住）====================
       为什么还要这一条：系统热键(WM_HOTKEY) 可能被游戏/反外挂的键盘钩子吞掉；
       Raw Input 虽然独立，但方向键是"扩展键"、VKey 常给 0xFF，而且能不能收到也受环境限制。
       这条通道完全不依赖"收消息"：每 15ms 直接问系统"Ctrl/Alt/方向键 现在按着没"（GetAsyncKeyState），
       从"没按"变成"按着"的那一瞬间触发一次 —— 只读状态，不注入、不模拟、不钩游戏，
       和程序里"按键通道③ 状态查询"是同一个手法（你按 X 能生效就是靠它）。
       它和另外两条通道共用 DoHotkeyAction 的去重窗口，所以一次按键只会推一次，不会三倍。 */

    void StartNudgePoll()
    {
        try
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                // 方向键 / 小键盘 / [ ] / I / S
                // 方向键 / 小键盘 / [ ] / I / S / A / W(显隐框) / Q(开关) / F1-F4 / 1-4（★ v7.9e 全都接进来）
                int[] keys = { 0x26, 0x28, 0x25, 0x27, 0x68, 0x62, 0x64, 0x66, 0x69, 0x63, 0x67, 0x61, 0xDB, 0xDD, 0x49, 0x53, 0x41, 0x57, 0x51, 0x70, 0x71, 0x72, 0x73, 0x31, 0x32, 0x33, 0x34, 0x52 };
                bool[] was = new bool[keys.Length];
                while (true)
                {
                    try
                    {
                        PollUltReleaseKey();
                        bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
                        bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
                        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                        for (int i = 0; i < keys.Length; i++)
                        {
                            bool now = (GetAsyncKeyState(keys[i]) & 0x8000) != 0;
                            bool edge = now && !was[i];
                            was[i] = now;
                            if (!ctrl || !alt) continue;          // 必须 Ctrl+Alt 一起按（免得在游戏里按方向键被误判）
                            if (!edge) continue;
                            int vk = keys[i];
                            string act = null;
                            if (vk == 0x26 || vk == 0x68) act = shift ? "nudge_h+" : "nudge_up";
                            else if (vk == 0x28 || vk == 0x62) act = shift ? "nudge_h-" : "nudge_down";
                            else if (vk == 0x25 || vk == 0x64) act = "nudge_left";
                            else if (vk == 0x27 || vk == 0x66) act = "nudge_right";
                            else if (vk == 0x69) act = "nudge_h+";
                            else if (vk == 0x63) act = "nudge_h-";
                            else if (vk == 0x67 || vk == 0xDB) act = "nudge_w-";
                            else if (vk == 0x61 || vk == 0xDD) act = "nudge_w+";
                            else if (vk == 0x49) act = "nudgetarget";
                            else if (vk == 0x53) act = "calibshot";
                            else if (vk == 0x52) act = "progressreset";
                            else if (vk == 0x41) act = "autoalign";
                            else if (vk == 0x57) act = "box";         // Ctrl+Alt+W 显隐检测框
                            else if (vk == 0x51) act = "toggle";      // Ctrl+Alt+Q 开始/停止
                            else if (vk == 0x70) act = "calibfull";   // F1
                            else if (vk == 0x71) act = "calibempty";  // F2
                            else if (vk == 0x72) act = "pause";       // F3
                            else if (vk == 0x73) act = "shot";        // F4
                            else if (vk == 0x31) act = "calibfull";   // 1
                            else if (vk == 0x32) act = "calibempty";  // 2
                            else if (vk == 0x33) act = "pause";       // 3
                            else if (vk == 0x34) act = "shot";        // 4
                            if (act != null) DoHotkeyAction(act, "按键轮询");
                        }
                    }
                    catch { }
                    System.Threading.Thread.Sleep(15);
                }
            });
            th.IsBackground = true;
            th.Name = "微调键轮询";
            th.Start();
            Log("✔ 局内快捷键轮询通道已启动（每 15ms 直接查按键状态：方向键/小键盘/[ ]/I/S/A/W/Q/F1-F4/1-4，配合 Ctrl+Alt；游戏吞掉系统热键时靠它）");
        }
        catch (Exception ex) { Log("⚠ 微调键轮询启动失败: " + ex.Message); }
    }

    void StartIconTimer()
    {
        try
        {
            if (iconThread != null) return;
            iconThreadRun = true;
            iconThread = new System.Threading.Thread(delegate ()
            {
                System.Diagnostics.Stopwatch sw = new System.Diagnostics.Stopwatch();
                System.Diagnostics.Stopwatch loopSw = System.Diagnostics.Stopwatch.StartNew();
                while (iconThreadRun)
                {
                    long gap = loopSw.ElapsedMilliseconds; loopSw.Restart();
                    if (gap > 0 && gap < 5000) { iconLoopSum += gap; iconLoopN++; if (gap > iconLoopMax) iconLoopMax = (int)gap; }
                    sw.Restart();
                    try { Icon2Tick(); }
                    catch (Exception ex)
                    {
                        if (Environment.TickCount - iconErrLogAt > 30000)
                        { iconErrLogAt = Environment.TickCount; Log("⚠ 图标扫描出错（已跳过这一轮，不影响击杀）：" + ex.Message); }
                    }
                    int spent = (int)sw.ElapsedMilliseconds;
                    if (spent >= 0 && spent < 5000) { iconScanSum2 += spent; iconScanN++; if (spent > iconScanMax) iconScanMax = spent; }
                    // 每 10 秒写一行（只在使命战场写，免得多人模式刷日志）
                    if (gameMode == 1 && Environment.TickCount - iconStatAt >= 10000)
                    {
                        iconStatAt = Environment.TickCount;
                        Log("战场背景音乐扫描线程（每 10 秒）：本轮平均 " + (iconScanN > 0 ? ((double)iconScanSum2 / iconScanN).ToString("0.0") : "?")
                            + "ms/次，最大 " + iconScanMax + "ms；循环间隔 平均 " + (iconLoopN > 0 ? ((double)iconLoopSum / iconLoopN).ToString("0.0") : "?")
                            + "ms/最大 " + iconLoopMax + "ms。");
                        iconScanSum2 = 0; iconScanN = 0; iconScanMax = 0; iconLoopSum = 0; iconLoopN = 0; iconLoopMax = 0;
                    }
                    // 战场模式 4ms 一轮（保证 80ms 快扫准点）；多人模式这两个扫描本来就不干活，睡久一点别空转
                    System.Threading.Thread.Sleep(gameMode == 1 ? 4 : 50);
                }
            });
            iconThread.IsBackground = true;
            iconThread.Name = "图标扫描";
            iconThread.Start();
            Log("✔ 战场背景音乐扫描线程已启动。");
        }
        catch (Exception ex) { Log("⚠ 图标扫描线程启动失败: " + ex.Message); }
    }

    /* 统计3个槽位内 左区 的金/蓝/红像素（隔点采样×4）     * 金色额外做两件事：     *   · 收紧颜色条件（红-绿 ≤ 30），把红字/粉橙泛光排除掉     *   · 单独统计"行首名字区"内的金色（判定用），并记录金色出现的 x 范围     */
    unsafe void CountSlots(Bitmap bmp, out double mean)
    {
        
for (int i = 0; i < 3; i++)
        {
            slotGoldPx[i] = 0; slotBluePx[i] = 0; slotRedPx[i] = 0;
            for (int b = 0; b < VICTIM_BINS; b++) victimBin[i, b] = 0;
            slotLeftGoldPx[i] = 0; slotGoldMinX[i] = int.MaxValue; slotGoldMaxX[i] = -1;
            slotRightGoldPx[i] = 0; slotLeftRedPx[i] = 0;      // ★ v6.9.4 左金/右金、左红分开数
        
}
        
long sum = 0, px = 0;
        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        
try
        {
            byte* basePtr = (byte*)bd.Scan0;
            
int stride = bd.Stride;
            
int baseY = slotY[0];
            
int zoneW = Math.Min(NAME_ZONE_W, bmp.Width);
            
for (int y = 0; y < bmp.Height; y += 2)
            {
                
int absY = baseY + y;
                
int slot = -1;
                
for (int s = 0; s < 3; s++)
                    if (s < slotCount && absY >= slotY[s] && absY < slotY[s] + ROW_H) { slot = s; break; }
                byte* row = basePtr + y * stride;
                
bool bright = (y % 8 == 0);
                
for (int x = 0; x < bmp.Width; x += 2)
                {
                    
byte b = row[x * 3], g = row[x * 3 + 1], r = row[x * 3 + 2];
                    
if (bright && (x % 8 == 0)) { sum += r + g + b; px++; 
}
                    
if (slot < 0) continue;
                    // 金色：淡金(红绿接近且都高) + 排除红/粉橙(红-绿>30)
                    if (r >= 225 && g >= 195 && b >= 115 && b <= 180 && (r - b) >= 80 && (g - b) >= 55 && (r - g) <= 30)
                    {
                        slotGoldPx[slot]++;
                        
if (x < zoneW) slotLeftGoldPx[slot]++;
                        // ★ v6.9.4 把金色按"左半 / 右半"分开数 —— 你说过：你被击杀时金色名字在【框的最右边】，
                        //   而你击杀别人时金色在【最左边】。分开数就能精确区分，不再靠"整行有金有红"这种松条件。
                        if (x * 100 / Math.Max(1, bmp.Width) >= 45) slotRightGoldPx[slot]++;
                        
if (x < slotGoldMinX[slot]) slotGoldMinX[slot] = x;
                        
if (x > slotGoldMaxX[slot]) slotGoldMaxX[slot] = x;
                    
}
                    
else if (b >= 150 && (b - r) >= 55 && (b - g) >= 30) slotBluePx[slot]++;
                    
else if (r >= 150 && (r - g) >= 60 && (r - b) >= 60)
                    {
                        slotRedPx[slot]++;
                        // ★ v6.9.4 左半的红字单独数：你被击杀时，敌人的红名在【最左边】
                        if (x * 100 / Math.Max(1, bmp.Width) < 55) slotLeftRedPx[slot]++;
                        // 受害区（右侧被杀者红字）横向分箱：用于"满列换行"检测
                        int vx = x - (victimX - FEED_X);
                        if (vx >= 0 && vx < victimW)
                        {
                            int vb = vx * VICTIM_BINS / Math.Max(1, victimW);
                            if (vb >= 0 && vb < VICTIM_BINS) victimBin[slot, vb]++;
                        }
                    }
                
}
            
}
        
}
        
finally { bmp.UnlockBits(bd); 
}
        
for (int i = 0; i < 3; i++)
        {
            slotGoldPx[i] *= 4; slotBluePx[i] *= 4; slotRedPx[i] *= 4; slotLeftGoldPx[i] *= 4;
        
}
        mean = px > 0 ? (double)sum / px / 3.0 : 0;
    
}
    
    readonly object logLock = new object();
    void Log(string msg) { lock (logLock) { logBuf.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ').AppendLine(msg); } }

    void FlushLog()
    {
        lock(logFlushLock)
        {
            string pending;
            lock(logLock){pending=logBuf.ToString();logBuf.Clear();}
            try
            {
                if(pending.Length>0)File.AppendAllText(Path.Combine(outDir,"运行日志.txt"),pending,new UTF8Encoding(false));
                lastLogFlush=DateTime.Now;
            }
            catch
            {
                lock(logLock){logBuf.Insert(0,pending);}
            }
        }
    }

    
[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string msg);
    
[DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);
    
static readonly int WM_SHOWME = RegisterWindowMessage("CODM_KillSoundHelper_ShowMe_2026");
    
const int HWND_BROADCAST = 0xFFFF;
    
[STAThread]
    static void Main(string[] args)
    {
        // 单实例：防止开两个程序（第二个实例快捷键必然注册失败、还会重复放音效）
        // ★ v6.8.3 例外：带 --adminrestart 启动的是"我自己用管理员身份重启出来的那一个"，
        //   它要等一下旧实例退出（旧实例收到参数后立刻退出），否则会误判成"已经有实例"而直接退出。
        bool adminRestart = (Array.IndexOf(args, "--adminrestart") >= 0);
        bool automaticStartup = Array.IndexOf(args, StartupRegistration.LaunchArgument)>=0;
        bool createdNew = false;
        System.Threading.Mutex mtx;
        try { mtx=new System.Threading.Mutex(true,"CODM_KillSoundHelper_OnlyOne",out createdNew); }
        catch(UnauthorizedAccessException) { if(automaticStartup)return; throw; }
        if (!createdNew && adminRestart)
        {
            for (int i = 0; i < 50 && !createdNew; i++)
            {
                System.Threading.Thread.Sleep(100);
                try { mtx.Dispose(); } catch { }
                mtx = new System.Threading.Mutex(true, "CODM_KillSoundHelper_OnlyOne", out createdNew);
            }
        }
        
if (!createdNew)
        {
            // 通知已经运行的那个实例把窗口弹出来，然后自己退出（不弹框，省事）
            try { if(!automaticStartup)PostMessage((IntPtr)HWND_BROADCAST, WM_SHOWME, IntPtr.Zero, IntPtr.Zero); 
} 
catch { 
}
            return;
        
}
        CalibrationDpi.Initialize();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        KillSoundApp app;
        try
        {
            app = new KillSoundApp();
        }
        catch (Exception ex)
        {
            // ★ v5.6：启动就崩的话，把原因写到 exe 同目录的"启动错误.txt"，方便一眼看出问题
            try
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "启动错误.txt"),
                    DateTime.Now.ToString() + "\r\n" + ex.ToString(), new UTF8Encoding(false));
            }
            catch { }
            return;
        }
        
if (Array.IndexOf(args, "--test") >= 0) app.testMode = true;
        
if (Array.IndexOf(args, "--playsound") >= 0) app.playTest = true;
        
if (Array.IndexOf(args, "--box") >= 0) app.showBoxOnStart = true;
        app.startupArgs = string.Join(" ", args);
        
if (app.showBoxOnStart) app.EnableBoxOnStart();
        
if (Array.IndexOf(args, "--tray") >= 0) { app.WindowState = FormWindowState.Minimized; app.HideToTray(); 
}
        if(automaticStartup)
        {
            if(app.Handle==IntPtr.Zero)return;
            app.Log("由 Windows 登录启动，主窗口在托盘。");
            app.FlushLog();
            using(ApplicationContext context=new ApplicationContext())
            {
                app.FormClosed+=delegate { context.ExitThread(); };
                // Passing a MainForm to Application.Run would show it immediately.
                Application.Run(context);
            }
        }
        else Application.Run(app);
        GC.KeepAlive(mtx);
    
}
}/* ==================== 可选小状态条（点击穿透）==================== */class OverlayForm : Form{
    
Label lbl;
    
const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020;
    
public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        
Size = new Size(430, 30);
        Location = new Point(10, 10);
        BackColor = Color.FromArgb(20, 20, 20);
        Opacity = 0.75;
        lbl = new Label();
        lbl.Dock = DockStyle.Fill;
        lbl.ForeColor = Color.LightGreen;
        lbl.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        lbl.TextAlign = ContentAlignment.MiddleCenter;
        lbl.Text = "击杀音效助手";
        
Controls.Add(lbl);
    
}
    
public void SetText(string t)
    {
        
try { 
if (lastTxt != t) { lastTxt = t; lbl.Text = t; 
} 
}
        
catch { 
}
    
}
    
string lastTxt = "";
    
protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
            
return cp;
        
}
    
}
    
protected override bool ShowWithoutActivation { get { 
return true; 
} 
}
}/* ==================== 图标区域框（校准用：把框对准图标出现的位置）==================== */class IconBoxForm : Form{
    
public int rx = 1300, ry = 700, rw = 260, rh = 260;
    
public double score = 0;
    
public bool hit = false;
    public string title = "图标区域";
    public string extra = "";
    
const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020;
    
static readonly Color KEY = Color.FromArgb(1, 2, 3);
    
static readonly Color C = Color.FromArgb(255, 140, 0);
    
static readonly Color CH = Color.FromArgb(0, 255, 60);
    Font f;
    
Pen pen, penH;
    
Brush br, brH, brBlack;
    
int lastPaint = 0; 
bool dirty = true;
    
public IconBoxForm(bool magenta = false, bool cyan = false, Color? tint = null)
    {
        Color cc = tint.HasValue?tint.Value:cyan ? Color.FromArgb(0, 220, 255) : (magenta ? Color.FromArgb(255, 0, 255) : Color.FromArgb(255, 140, 0));
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = KEY; TransparencyKey = KEY;
        f = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        pen = new Pen(cc, 2f); penH = new Pen(Color.FromArgb(0, 255, 60), 3f);
        br = new SolidBrush(cc); brH = new SolidBrush(Color.FromArgb(0, 255, 60)); brBlack = new SolidBrush(Color.Black);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        Relayout();
    
}
    
public void SetRoi(int x, int y, int w, int h)
    {
        
if (x == rx && y == ry && w == rw && h == rh) return;
        rx = x; ry = y; rw = w; rh = h;
        Relayout();
    
}
    
public void SetState(bool hitNow, double sc)
    {
        
if (hit == hitNow && Math.Abs(score - sc) < 0.005) return;
        hit = hitNow; score = sc; dirty = true;
    
}
    
void Relayout()
    {
        Bounds = new Rectangle(rx - 4, ry - 4, rw + 8, rh + 34);
        dirty = true;
    
}
    
public void Pump()
    {
        
int t = Environment.TickCount;
        
if (!dirty) return;
        
if (lastPaint != 0 && t - lastPaint < 200) return;
        dirty = false; lastPaint = t;
        
try { Invalidate(); 
} 
catch { 
}
    
}
    
public void ForceRepaint() { lastPaint = 0; dirty = true; Pump(); 
}
    
protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
            
return cp;
        
}
    
}
    
protected override bool ShowWithoutActivation { get { 
return true; 
} 
}
    
protected override void OnPaintBackground(PaintEventArgs e) { e.Graphics.Clear(KEY); 
}
    
protected override void OnPaint(PaintEventArgs e)
    {
        
Graphics g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
        
Rectangle r = new Rectangle(4, 4, rw, rh);
        g.DrawRectangle(hit ? penH : pen, r);
        
string cap = title + "(" + rw + "x" + rh + ")";
        if (extra.Length > 0) cap += " " + extra;
        else cap += " 命中率" + (score * 100).ToString("0") + "%";
        if (hit) cap += extra.Length > 0 ? "  ★检测到" : " ★出现";
        SizeF sz = g.MeasureString(cap, f);
        float ty = r.Bottom + 4;
        g.FillRectangle(hit ? brH : br, 4, ty, sz.Width + 6, sz.Height + 2);
        g.DrawString(cap, f, brBlack, 7, ty + 1);
    
}
    
protected override void Dispose(bool disposing)
    {
        
if (disposing)
        {
            
if (f != null) f.Dispose();
            
if (pen != null) pen.Dispose();
            
if (penH != null) penH.Dispose();
            
if (br != null) br.Dispose();
            
if (brH != null) brH.Dispose();
            
if (brBlack != null) brBlack.Dispose();
        
}
        base.Dispose(disposing);
    
}
}/* ==================== 检测框（校准用，鼠标点击穿透）==================== * 性能要点（避免卡顿）： *   1) 窗口只覆盖"检测区+标注"这一小块，不做全屏透明窗（全屏色键合成极耗性能） *   2) 只有校准值或"是否命中"发生变化时才重绘；且最快 150ms 重绘一次 *   3) 画笔/画刷/字体全部缓存复用，不在 OnPaint 里 new *   颜色用黄/绿：不匹配金/蓝/红判定条件，不影响检测 */class BoxForm : Form{
    public int slotCount = 3;
    int[] sy = new int[3] { 524, 564, 604 };
    bool[] sg = new bool[3];
    
int rh = 34, fx = 20, fw = 300;
    
const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020;
    
static readonly Color KEY = Color.FromArgb(1, 2, 3);
    
static readonly Color C_IDLE = Color.FromArgb(255, 230, 0);
    
static readonly Color C_HIT = Color.FromArgb(0, 255, 60);
    
readonly string[] names = { "槽1 最新击杀", "槽2", "槽3 最旧" };
    Font f;
    
Pen penIdle, penHit;
    
Brush brIdle, brHit, brBlack;
    Rectangle[] rects = new Rectangle[3];
    string[] caps = new string[3];
    
int lastPaint = 0;
    
bool dirty = true;
    
public BoxForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = KEY;
        TransparencyKey = KEY;
        ClientSize = new Size(560, 140);
        f = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        penIdle = new Pen(C_IDLE, 2f);
        penHit = new Pen(C_HIT, 3f);
        brIdle = new SolidBrush(C_IDLE);
        brHit = new SolidBrush(C_HIT);
        brBlack = new SolidBrush(Color.Black);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        Relayout();
          // 先用默认值摆好位置，之后按需微调
        dirty = false;
        lastPaint = 0;
    
}
    /* 外部每帧调用：只有数据变化才重绘（且限制频率） */
    public void SetData(int[] ys, int rowH, int feedX, int feedW, bool[] gold)
    {
        
bool chg = false;
        
for (int i = 0; i < 3; i++)
        {
            
if (sy[i] != ys[i]) { sy[i] = ys[i]; chg = true; 
}
            
if (sg[i] != gold[i]) { sg[i] = gold[i]; chg = true; 
}
        
}
        
if (rh != rowH) { rh = rowH; chg = true; 
}
        
if (fx != feedX || fw != feedW) { fx = feedX; fw = feedW; chg = true; 
}
        
if (!chg) return;
        dirty = true;
        Relayout();
    
}
    /* 让窗口只覆盖需要显示的范围：从最上一行往上 8px，到最下一行往下 8px */
    void Relayout()
    {
        
int top = Math.Min(sy[0], Math.Min(sy[1], sy[2])) - 8;
        
int lastY = slotCount >= 3 ? Math.Max(sy[0], Math.Max(sy[1], sy[2])) : (slotCount == 2 ? Math.Max(sy[0], sy[1]) : sy[0]);
        int bot = lastY + rh + 26;   // 底部留一行提示
        int left = Math.Max(0, fx - 8);
        
int w = fw + 250;
        
int scrW = Screen.PrimaryScreen.Bounds.Width;
        
if (left + w > scrW) left = Math.Max(0, scrW - w);
        
int h = Math.Max(30, bot - top);
        /* ★ v7.9d 【真 bug 修复】以前这里算了 top/left/w/h 却从不移动窗口 ——
           窗口永远钉在屏幕左上角 560x140 里，所以"数值变了、框却不动"。
           现在让窗口跟着框的位置/大小走（和破甲那个 IconBoxForm 一样）。 */
        try
        {
            int sw2 = Screen.PrimaryScreen.Bounds.Width, sh2 = Screen.PrimaryScreen.Bounds.Height;
            int nw = Math.Max(200, Math.Min(w, sw2));
            int nh = Math.Max(60, Math.Min(h, sh2));
            int nx = Math.Max(0, Math.Min(left, sw2 - nw));
            int ny = Math.Max(0, Math.Min(top, sh2 - nh));
            if (Bounds.X != nx || Bounds.Y != ny || Bounds.Width != nw || Bounds.Height != nh)
                Bounds = new Rectangle(nx, ny, nw, nh);
        }
        catch { }
        
if (top < 0) top = 0;
for (int i = 0; i < 3; i++)
        {
            rects[i] = new Rectangle(fx - left, sy[i] - top, fw, rh);
            if (i >= slotCount) { rects[i] = Rectangle.Empty; caps[i] = ""; }
            caps[i] = names[i] + "  y" + sy[i] + "~" + (sy[i] + rh) + (sg[i] ? "  ★我击杀" : "");
        
}
        Repaint();
    
}
    
void Repaint()
    {
        dirty = true;
        
int t = Environment.TickCount;
        
if (lastPaint != 0 && t - lastPaint < 150) return;   // 最快 150ms 一次
        dirty = false;
        lastPaint = t;
        
try { Invalidate(); 
} 
catch { 
}
    
}
    /* 定时器兜底：把被限速跳过的重绘补上（由外部 ~50ms 调一次） */
    public void Pump()
    {
        
if (dirty) { dirty = false; lastPaint = Environment.TickCount; 
try { Invalidate(); 
} 
catch { 
} 
}
    
}
    /* 显示时强制画一次 */
    public void ForceRepaint()
    {
        lastPaint = 0; dirty = true; Repaint();
    
}
    
protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
            
return cp;
        
}
    
}
    
protected override bool ShowWithoutActivation { get { 
return true; 
} 
}
    
protected override void OnPaintBackground(PaintEventArgs e) { e.Graphics.Clear(KEY); 
}
    
protected override void OnPaint(PaintEventArgs e)
    {
        
Graphics g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
        
for (int i = 0; i < slotCount && i < 3; i++)
        {
            
if (rects[i].Width <= 0) continue;
            
Rectangle r = rects[i];
            
bool on = sg[i];
            g.DrawRectangle(on ? penHit : penIdle, r);
            SizeF sz = g.MeasureString(caps[i], f);
            float tx = r.Right + 10;
            
if (tx + sz.Width + 6 > Width) tx = Math.Max(2, Width - sz.Width - 8);
            g.FillRectangle(on ? brHit : brIdle, tx, r.Top, sz.Width + 6, sz.Height + 2);
            g.DrawString(caps[i], f, brBlack, tx + 3, r.Top + 1);
        
}
        // 底部提示：怎么关掉这个框
        g.DrawString("关闭本框：Ctrl+Alt+W ／ 托盘右键→关闭检测框 ／ 主窗口按 Esc", f, brIdle, 6, Height - 20);
    
}
    
protected override void Dispose(bool disposing)
    {
        
if (disposing)
        {
            
if (f != null) f.Dispose();
            
if (penIdle != null) penIdle.Dispose();
            
if (penHit != null) penHit.Dispose();
            
if (brIdle != null) brIdle.Dispose();
            
if (brHit != null) brHit.Dispose();
            
if (brBlack != null) brBlack.Dispose();
        
}
        base.Dispose(disposing);
    
}
}
/* ★ v6.3 屏幕提示小窗：暂停/恢复/标定时在屏幕上方弹一下，2 秒后自己消失
 *   作用：你在游戏里按键之后，能立刻看到"到底生效了没有"，不用切出来看界面。 */

class ToastForm : Form
{
    Timer t;
    public ToastForm(string text, int y)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(18, 18, 18);
        Opacity = 0.88;
        Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
        Label l = new Label();
        l.Text = text;
        l.AutoSize = true;
        l.ForeColor = Color.White;
        l.Font = Font;
        l.BackColor = Color.Transparent;
        l.Location = new Point(22, 16);
        Controls.Add(l);
        int w = TextRenderer.MeasureText(text, Font).Width + 46;
        int h = 62;
        int sw = Screen.PrimaryScreen.Bounds.Width;
        Bounds = new Rectangle((sw - w) / 2, y, w, h);
        t = new Timer();
        t.Interval = 2200;
        t.Tick += delegate { t.Stop(); try { Close(); } catch { } };
        t.Start();
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080;   // NOACTIVATE | TOOLWINDOW
            return cp;
        }
    }
}

/* ==================== ★ v7.5 校准截图预览窗口 ====================
   显示"带框的那张画面"（Ctrl+Alt+S 拍的）。按 Esc 收起，不退出、不占检测资源。 */
class ShotForm : Form
{
    PictureBox pic;
    Bitmap cur;
    public ShotForm()
    {
        Text = "校准截图（框已经画在图上）";
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        KeyPreview = true;
        BackColor = Color.FromArgb(28, 28, 32);
        ClientSize = new Size(1100, 680);
        pic = new PictureBox();
        pic.Dock = DockStyle.Fill;
        pic.SizeMode = PictureBoxSizeMode.Zoom;
        pic.BackColor = Color.Black;
        Controls.Add(pic);
        Label hint = new Label();
        hint.Dock = DockStyle.Bottom;
        hint.Height = 36;
        hint.ForeColor = Color.White;
        hint.TextAlign = ContentAlignment.MiddleLeft;
        hint.Text = "  黄框=击杀栏行（绿=判为我的击杀）｜青框=准星标记框｜橙框=破甲图标框｜品红框=开局倒计时框    Esc 或点画面收起";
        Controls.Add(hint);
        KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; } };
        pic.MouseClick += delegate { Hide(); };
    }
    /* ★ 关键：这个窗口"不抢焦点"。独占全屏的游戏一旦失去焦点就会最小化，
       所以游戏里按 Ctrl+Alt+S 拍照时，预览窗只会在后台出现（不会把你从游戏里踢出来），
       想看图时切到桌面就能看到它。 */
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000;      // WS_EX_NOACTIVATE
            return cp;
        }
    }
    public void SetImage(Bitmap b)
    {
        try
        {
            if (cur != null) { try { cur.Dispose(); } catch { } }
            cur = b;
            pic.Image = null;
            pic.Image = cur;
        }
        catch { }
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        base.OnFormClosing(e);
    }
}


// v10 battle-only recognition. No game memory access, injection, or external dependencies.
// New BR HUD. The mask records both vest halves and the crack between them.
// Reference: 1920x1080 capture, crop (1039,579)–(1084,636), 2026-11-15.
struct HudKnockMatch
{
    public Rectangle Location;
    public double Score;
    public bool Hit { get { return Score>0; } }
    public bool NearRed;
}

sealed class HudKnockDetector
{
    public const string RegionId="knockhud";
    // Red badge reference at 1920x1080. The broad frame leaves room for HUD offsets.
    public static readonly RectangleF DefaultRegion=new RectangleF(808f/1920,264f/1080,208f/1920,86f/1080);
    // Each group samples the brighter stroke against its adjacent red background in one animation pose.
    static readonly byte[][] Pairs={
        Convert.FromBase64String("PQ88CzoPPAs/Gj8ePRJADzYYMhYmHSIbMxoyFi4XMRQ6EjgOMBoyFiUTJhcyDzETKhEsDy4UMRQvHSsfNhUyFikaJhc6GDscNRExEisULRAjHx8eIhUmFx8WHBMsGiod"),
        Convert.FromBase64String("Pg49CzsPPQs+EUANQBo8HDIOMRIqEC0PNRAxEisTLQ8vDS0PJRIjDi4VMRIzGjIWNhgyFigbJhc6Cz0LMBoyFi8dKx8qGCYXOhg8HCMfHx4gFiEaOhI4Dj0YPBwrCycN"),
        Convert.FromBase64String("Pg4/Cy8WMhMpECYNPxs9HDsOPgsuHSsfJhEmDTIOLxAhFSUXKBslGD4YPRw5Gj0cLBMvEDEZMhUqGCYWNBkyFTgVNBM1DzMTOBE0Ey8NLxAlHSIbJBQlFzwSQBMiHx8e"),
        Convert.FromBase64String("LhYvEioYJhc3EjYOLRsrHykRJw0oGyUYKxUnFjQYMhQwHSwfIBYfEyUeIhsjFSYYOxg/FjYVMhMsEjAUNBE3DiYTJQ86EDsMMA8vEjEXMhM9H0AfORU9EzYcNR8iHh4d"),
        Convert.FromBase64String("NRc4GjQbOBo0EzQPKhMmEzEaLh0lFiUaLhouHTcaOBcnGyUaLhcuEyoYJhkuETIQIhUmEyQbIx0rEC0OQA4/CzcSNA89Dz8LJxMkFDERNA8+HzofOAw4EA==")
    };

    sealed class Pattern
    {
        public readonly int[] Red, ExtendedRed;
        public readonly int[][] Bright, Dark;
        public readonly Rectangle Origins;
        public readonly int OffsetX, OffsetY, Width, Height, ExtensionWidth;

        public Pattern(Size image,int stride,double sx,double sy)
        {
            Func<int,int,int> offset=(x,y)=>(int)Math.Round(y*sy)*stride+(int)Math.Round(x*sx)*3;
            Red=new int[15];
            int k=0;
            for(int y=12;y<30;y+=4)for(int x=12;x<24;x+=4)Red[k++]=offset(x,y);
            ExtendedRed=new int[9];
            k=0;
            for(int y=13;y<=29;y+=8)for(int x=83;x<=99;x+=8)ExtendedRed[k++]=offset(x,y);

            Bright=new int[Pairs.Length][];Dark=new int[Pairs.Length][];
            for(int i=0;i<Pairs.Length;i++)
            {
                byte[] points=Pairs[i];
                Bright[i]=new int[points.Length/4];Dark[i]=new int[points.Length/4];
                for(int j=0;j<Bright[i].Length;j++)
                {
                    int at=j*4;
                    Bright[i][j]=offset(points[at],points[at+1]);
                    Dark[i][j]=offset(points[at+2],points[at+3]);
                }
            }
            OffsetX=(int)Math.Round(90*sx);OffsetY=(int)Math.Round(39*sy);
            Width=(int)Math.Round(80*sx);Height=(int)Math.Round(42*sy);
            ExtensionWidth=(int)Math.Round(100*sx);
            Origins=new Rectangle(0,0,Math.Max(0,image.Width-Width+1),Math.Max(0,image.Height-Height+1));
        }
    }

    Pattern[] patterns;
    Size imageSize,viewportSize;
    int scanStride;
    Point lastKnown=new Point(-1,-1);

    void Configure(Size frame,Size viewport,int stride)
    {
        if(frame==imageSize && viewport==viewportSize && stride==scanStride)return;
        imageSize=frame;viewportSize=viewport;scanStride=stride;
        lastKnown=new Point(-1,-1);
        double x=viewport.Width/1920.0,y=viewport.Height/1080.0;
        var shapes=new List<Pattern>{new Pattern(frame,stride,y,y)};
        if(Math.Abs(x-y)>y*.06)
        {
            shapes.Add(new Pattern(frame,stride,x,x));
            shapes.Add(new Pattern(frame,stride,x,y));
        }
        patterns=shapes.ToArray();
    }

    static unsafe bool RedPixel(byte* p)
    {
        int b=p[0],g=p[1],r=p[2];
        return r>=143 && r-g>=52 && r-b>=52 && Math.Abs(g-b)<=30 && g<=140;
    }

    static unsafe bool RedBody(byte* origin,int[] samples)
    {
        if(!RedPixel(origin+samples[0]) && !RedPixel(origin+samples[4]) &&
           !RedPixel(origin+samples[8]) && !RedPixel(origin+samples[13]))return false;
        int missing=0;
        foreach(int sample in samples)if(!RedPixel(origin+sample) && ++missing>3)return false;
        return true;
    }

    static unsafe double Shape(byte* origin,Pattern pattern)
    {
        for(int k=0;k<pattern.Bright.Length;k++)
        {
            int[] bright=pattern.Bright[k],dark=pattern.Dark[k];
            int errors=0,strong=0;
            for(int i=0;i<bright.Length;i++)
            {
                byte* p=origin+bright[i];byte* n=origin+dark[i];
                int difference=p[0]+p[1]-n[0]-n[1];
                if(difference<24 && ++errors>bright.Length/8)break;
                if(difference>=40)strong++;
            }
            if(errors<=bright.Length/8 && strong>=(bright.Length+1)/2)
                return (bright.Length-errors)/(double)bright.Length;
        }
        return 0;
    }

    unsafe bool Search(byte* start,Pattern pattern,Rectangle area,int step,ref HudKnockMatch match)
    {
        area.Intersect(pattern.Origins);
        for(int y=area.Top;y<area.Bottom;y+=step)
        {
            byte* row=start+y*scanStride;
            for(int x=area.Left;x<area.Right;x+=step)
            {
                byte* origin=row+x*3;
                if(!RedBody(origin,pattern.Red))continue;
                if(x+pattern.ExtensionWidth<=imageSize.Width)
                {
                    int red=0;
                    foreach(int point in pattern.ExtendedRed)if(RedPixel(origin+point))red++;
                    if(red>=8)continue; // Elimination badge stays red across the victim-name strip.
                }
                double score=Shape(origin,pattern);
                if(score<=0)continue;
                match.Location=new Rectangle(x,y,pattern.Width,pattern.Height);
                match.Score=score;lastKnown=match.Location.Location;
                return true;
            }
        }
        return false;
    }

    public unsafe HudKnockMatch Scan(Bitmap image,Size viewport,Point origin)
    {
        HudKnockMatch match=new HudKnockMatch();
        BitmapData data=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            Configure(image.Size,viewport,data.Stride);
            byte* start=(byte*)data.Scan0;
            foreach(Pattern pattern in patterns)
            {
                if(lastKnown.X>=0 && pattern.Origins.Contains(lastKnown))
                {
                    match.NearRed|=RedBody(start+lastKnown.Y*scanStride+lastKnown.X*3,pattern.Red);
                    if(Search(start,pattern,new Rectangle(lastKnown.X-3,lastKnown.Y-2,7,5),1,ref match))return match;
                }
                int expectedX=viewport.Width/2-pattern.OffsetX-origin.X;
                int expectedY=(int)Math.Round(viewport.Height*.30)-pattern.OffsetY-origin.Y;
                if(Search(start,pattern,new Rectangle(expectedX-9,expectedY-5,25,12),1,ref match))return match;
            }
            foreach(Pattern pattern in patterns)
            {
                if(Search(start,pattern,pattern.Origins,2,ref match))return match;
            }
            return match;
        }
        finally{image.UnlockBits(data);}
    }
}

sealed class HudKnockLatch
{
    const int GoneMs=90;
    bool needsBaseline=true,latched,missing;
    int missingSince;

    public void Reset()
    {
        needsBaseline=true;latched=missing=false;
    }

    public bool Observe(HudKnockMatch match,int now)
    {
        if(needsBaseline)
        {
            needsBaseline=false;
            if(match.Hit){latched=true;}
            return false;
        }
        if(missing && unchecked(now-missingSince)>=GoneMs){latched=false;missing=false;}
        if(!match.Hit)
        {
            if(match.NearRed)missing=false;
            else if(latched && !missing)
            {
                missing=true;missingSince=now;
            }
            return false;
        }
        missing=false;
        if(latched)return false;
        latched=true;
        return true;
    }
}

sealed class CountdownOneDetector
{
    // Relative to the upper left of the "1" in a 1920x1080 BR HUD.
    // Each title anchor pairs a light stroke of 部署倒数 with its adjacent dark outline.
    const string DigitPoints = "AwIFAgEEAwQFBAkECwQNBAEGBQYHBgkGCwYFCAcICQgLCAkKCwoNCgkMDQwJDgsODQ4JEA0QCRILEg0SCxQNFAkWCxYJGAsYDRgJGg0aCRwLHA0cCx4NHgkgCyAJIgsiDSIJJAskCSYLJg0mCSgNKAkqCyoNKgssDSwJLgsuCTALMA0wCTINMgE0AzQFNAk0CzQNNA80ETQVNAE2AzYFNgk2CzYNNg82EzYVNhc2ATgFOAc4CTgLOA84ETgTOBU4";
    const string EmptyPoints = "/QQVBBkEEwYXBhsGFQgZCBMKFwobCgEMBQwVDBsM/w4FDhUOGQ7/EAMQExAZEP0SAxITEhcS/RQBFAUUFxQbFAEWBRYVFhsW/xgDGBUYGRj/GgMaExoZGv0cARwTHBcc/R4BHgUeFx4bHv8gBSAVIBsg/yIDIhUiGSL9JAMkEyQZJP0mASYTJhcmGyYBKAUoFygbKP8qBSoVKhkq/ywDLBUsGSz9LgMuEy4XLv0w/TI=";
    const string TitlePoints = "3aLdpd2o3aXWqNal65zonN+u4q7Xotel6qHnoeWc6Jzbm9ue5aXipQWiBZ8AmwOb85v2mwGkAaf5m/ab/J78m/Sq9KcFmQWb9KH0n/Wu+K4PnxKfGq4aqyCfHp8bnxifD6MSoxqoGqsgpR6lFZ8SnxWoEqgPqRKpLKgspTucOJwwrTCqLKIspTOiM6UzqDOlOaE2oUCfPp8/pDykOqU4pQ==";
    static readonly byte[] Digit=Convert.FromBase64String(DigitPoints);
    static readonly byte[] Empty=Convert.FromBase64String(EmptyPoints);
    static readonly byte[] Title=Convert.FromBase64String(TitlePoints);
    static readonly Point[] TitleOffsets={Point.Empty,new Point(-1,0),new Point(1,0),new Point(0,-1),new Point(0,1),
        new Point(-1,-1),new Point(1,-1),new Point(-1,1),new Point(1,1),new Point(-2,0),new Point(2,0),
        new Point(0,-2),new Point(0,2),new Point(-2,-1),new Point(2,-1),new Point(-2,1),new Point(2,1)};

    public const string RegionId = "start1";
    public static readonly RectangleF DefaultRegion=new RectangleF(1150f/2560,225f/1440,260f/2560,288f/1440);

    sealed class Pattern
    {
        public int[] Digit, Empty, Light, Outline;
        public Rectangle Origins;
        public int OffsetX, OffsetY, Width, Height;

        public Pattern(Size size,double sx,double sy)
        {
            int minX=0,minY=0,maxX=0,maxY=0;
            Func<byte[],int,int[]> points=delegate(byte[] src,int stride)
            {
                var offsets=new List<int>();
                for(int i=0;i<src.Length;i+=stride)
                {
                    int x=(int)Math.Round(unchecked((sbyte)src[i])*sx);
                    int y=(int)Math.Round(unchecked((sbyte)src[i+1])*sy);
                    minX=Math.Min(minX,x);minY=Math.Min(minY,y);maxX=Math.Max(maxX,x);maxY=Math.Max(maxY,y);
                    offsets.Add(y*size.Width+x);
                }
                return offsets.ToArray();
            };
            Digit=points(CountdownOneDetector.Digit,2);
            Empty=points(CountdownOneDetector.Empty,2);
            Light=points(Title,4);
            byte[] outline=new byte[Title.Length/2];
            for(int i=0;i<outline.Length;i+=2)
            {
                outline[i]=Title[i*2+2];
                outline[i+1]=Title[i*2+3];
            }
            Outline=points(outline,2);
            Origins=Rectangle.FromLTRB(3-minX,3-minY,size.Width-maxX-3,size.Height-maxY-3);
            OffsetX=(int)Math.Round(12*sx);OffsetY=(int)Math.Round(28*sy);
            Width=(int)Math.Round(26*sx);Height=(int)Math.Round(58*sy);
        }
    }

    Size imageSize, viewportSize;
    byte[] yellow,luma;
    Pattern[] patterns;

    void Configure(Size image,Size viewport)
    {
        if(image==imageSize && viewport==viewportSize)return;
        if(image!=imageSize)
        {
            yellow=new byte[image.Width*image.Height];
            luma=new byte[yellow.Length];
        }
        imageSize=image;viewportSize=viewport;
        double x=viewport.Width/1920.0,y=viewport.Height/1080.0;
        var shapes=new List<Pattern>{new Pattern(image,y,y)};
        if(Math.Abs(x-y)>.06*y)
        {
            shapes.Add(new Pattern(image,x,x));
            shapes.Add(new Pattern(image,x,y));
        }
        patterns=shapes.ToArray();
    }

    unsafe bool FillMasks(Bitmap image)
    {
        BitmapData bits=image.LockBits(new Rectangle(Point.Empty,imageSize),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        int count=0;
        try
        {
            for(int y=0,i=0;y<image.Height;y++)
            {
                byte* p=(byte*)bits.Scan0+y*bits.Stride;
                for(int x=0;x<image.Width;x++,p+=3,i++)
                {
                    int b=p[0],g=p[1],r=p[2];
                    byte ink=r>=142 && g>=127 && r-b>=44 && g-b>=39 && r-g<=39 && g-r<=24 ? (byte)1 : (byte)0;
                    yellow[i]=ink;count+=ink;
                    luma[i]=(byte)((r+2*g+b)>>2);
                }
            }
        }
        finally { image.UnlockBits(bits); }
        return count>=Math.Max(30,(int)(260.0*viewportSize.Width*viewportSize.Height/(1920*1080)));
    }

    double Score(Pattern p,int origin)
    {
        int early=0;
        for(int k=0;k<8;k++)early+=yellow[origin+p.Digit[(k*2+1)*p.Digit.Length/16]];
        if(early<6)return 0;

        int stray=0;
        foreach(int point in p.Empty)if(yellow[origin+point]!=0 && ++stray>12)return 0;
        int digit=0;
        foreach(int point in p.Digit)digit+=yellow[origin+point];
        if(digit*100<p.Digit.Length*86)return 0;

        int titleBest=0;
        foreach(Point d in TitleOffsets)
        {
            int at=origin+d.Y*imageSize.Width+d.X, title=0;
            for(int i=0;i<p.Light.Length;i++)
            {
                int light=luma[at+p.Light[i]];
                if(light>=100 && light-luma[at+p.Outline[i]]>=19)title++;
            }
            if(title>titleBest)titleBest=title;
            if(title>=p.Light.Length*9/10)break;
        }
        if(titleBest*100<p.Light.Length*62)return 0;
        return (digit/(double)p.Digit.Length+titleBest/(double)p.Light.Length)*.5;
    }

    void Search(Pattern p,Rectangle area,int step,ref double best,ref Rectangle digit)
    {
        area.Intersect(p.Origins);
        for(int y=area.Top;y<area.Bottom;y+=step)
            for(int x=area.Left;x<area.Right;x+=step)
            {
                double score=Score(p,y*imageSize.Width+x);
                if(score<=best)continue;
                best=score;digit=new Rectangle(x,y,p.Width,p.Height);
                if(best>=.98)return;
            }
    }

    public bool Find(Bitmap image,Size viewport,Point roiOrigin,out Rectangle digit,out double score)
    {
        digit=Rectangle.Empty;score=0;
        Configure(image.Size,viewport);
        if(!FillMasks(image))return false;
        foreach(Pattern p in patterns)
        {
            Point expected=new Point(viewport.Width/2-p.OffsetX-roiOrigin.X,
                (int)Math.Round(viewport.Height*.30)-p.OffsetY-roiOrigin.Y);
            Search(p,new Rectangle(expected.X-4,expected.Y-4,9,9),1,ref score,ref digit);
            if(!digit.IsEmpty)return true;
        }
        foreach(Pattern p in patterns)
        {
            Search(p,p.Origins,2,ref score,ref digit);
            if(!digit.IsEmpty)return true;
        }
        return false;
    }
}

sealed class BattleCountdownClock
{
    public const int DelayMs=1500;
    const int ConfirmWindowMs=180;
    const int ReappearMs=800;
    readonly object gate=new object();
    long first=-1,seen=-1,due=-1,lastScheduled=-1;
    int armedGeneration;

    public void Reset()
    {
        lock(gate){first=seen=due=-1;}
    }

    public bool Observe(bool hit,long now,int generation,int minGap)
    {
        lock(gate)
        {
            if(!hit){if(first>=0)seen=first=-1;return false;}
            long previous=seen;seen=now;
            if(previous<0 || now-previous>ReappearMs)
            {
                first=now;
                return false;
            }
            if(first<0)return false;
            if(now-first>ConfirmWindowMs)
            {
                first=now;
                return false;
            }
            long appeared=first;first=-1;
            if(due>=0 || (lastScheduled>=0 && now-lastScheduled<minGap))return false;
            lastScheduled=appeared;due=appeared+DelayMs;armedGeneration=generation;
            return true;
        }
    }

    public bool TakeDue(long now,out int generation,out long elapsed)
    {
        lock(gate)
        {
            generation=armedGeneration;elapsed=0;
            if(due<0 || now<due)return false;
            elapsed=now-(due-DelayMs);due=-1;
            return true;
        }
    }
}


sealed class BlueArmorDetector
{
    internal const double HitScore = .92;
    internal const double StrongScore = .96;
    internal const double HoldScore = .86;
    const int ReferenceWidth = 45, ReferenceHeight = 57;
    const string ReferenceImage = "iVBORw0KGgoAAAANSUhEUgAAAC0AAAA5CAIAAAAtPzVAAAABM0lEQVR4nO1Y0RLCIAwj3P7/l+OdU8/bBpS2sHqSR9dCTEvJltLCQnygHUK+YwXBl7mCxJxiACIlPpBL8p1r1QP9hdAiSl1y4zkQUg8yBo80isrmvyQ5iQerTzHtvGBAaTQ8OOAQefYHDDrlCGIkLz1g7pgcQYzUxYNqEgK1Zt1zpKE/2PYQXrPkV+79HeXOIODSvDIebIhvp9LnTynYD3XqhRWi9Aeuf6bsFAClOEzVg24GYHpdyND9selToZ2w5DnXpAdTAD14rx97wduIqPTAcWzM9mP12TWRBy5IuFTIOj/gQaLfJycPXPV4Hw+cnYAHiTIPoDIuMUAkZX/AY2/xgqT/FPH3HzwW6CY9Sqqovr2a/Qfp8ipVvV/w/Aed2+zR6LwO++85yJae+C16YeHf8ADin1tvpXlbbgAAAABJRU5ErkJggg==";
    static readonly byte[] Reference = LoadReference();

    sealed class Pattern
    {
        public int Width, Height, MaxMissing, MaxFilled;
        public int[] Vest, Crack, VestProbes, CrackProbes;
    }

    Pattern[] patterns;
    Size frameSize, viewportSize;
    byte[] blue;
    int minimumBlue;
    Point last = new Point(-1,-1);

    public void ClearLocation() { last = new Point(-1,-1); }

    static byte[] LoadReference()
    {
        var mask = new byte[ReferenceWidth*ReferenceHeight];
        using (var stream = new MemoryStream(Convert.FromBase64String(ReferenceImage)))
        using (var bitmap = new Bitmap(stream))
        {
            for (int y=0; y<ReferenceHeight; y++)
                for (int x=0; x<ReferenceWidth; x++)
                {
                    Color pixel=bitmap.GetPixel(x,y);
                    mask[y*ReferenceWidth+x] = pixel.G>127 ? (byte)1 : pixel.R>127 ? (byte)2 : (byte)0;
                }
        }
        return mask;
    }

    static int[] Probes(List<int> offsets, int count)
    {
        int[] result = new int[Math.Min(count, offsets.Count)];
        for (int i=0; i<result.Length; i++) result[i]=offsets[i*offsets.Count/result.Length];
        return result;
    }

    static Pattern Scale(double scale, int stride)
    {
        int w = Math.Max(8, (int)Math.Round(ReferenceWidth*scale));
        int h = Math.Max(8, (int)Math.Round(ReferenceHeight*scale));
        var vest = new List<int>();
        var crack = new List<int>();
        for (int y=0; y<h; y++)
            for (int x=(y&1); x<w; x+=2)
            {
                int sourceX = Math.Min(ReferenceWidth-1, (int)((x+.5)*ReferenceWidth/w));
                int sourceY = Math.Min(ReferenceHeight-1, (int)((y+.5)*ReferenceHeight/h));
                byte kind = Reference[sourceY*ReferenceWidth+sourceX];
                if (kind==1) vest.Add(y*stride+x);
                else if (kind==2) crack.Add(y*stride+x);
            }
        return new Pattern { Width=w, Height=h, Vest=vest.ToArray(), Crack=crack.ToArray(),
            VestProbes=Probes(vest,12), CrackProbes=Probes(crack,8),
            MaxMissing=(int)(vest.Count*(1-HoldScore)) + 1, MaxFilled=(int)(crack.Count*.27) };
    }

    void Configure(Size frame, Size viewport)
    {
        if (frame==frameSize && viewport==viewportSize) return;
        if (frame!=frameSize) blue=new byte[frame.Width*frame.Height];
        frameSize=frame; viewportSize=viewport;
        ClearLocation();
        double xScale=Math.Max(.3, viewport.Width/1920.0), yScale=Math.Max(.3, viewport.Height/1080.0);
        double minScale=Math.Min(xScale,yScale);
        minimumBlue=Math.Max(16, (int)(400*minScale*minScale));
        var scales=new List<double>{yScale, yScale*.94, yScale*1.06};
        if (Math.Abs(xScale-yScale) > yScale*.08) scales.Add(xScale);
        patterns=new Pattern[scales.Count];
        for (int i=0;i<scales.Count;i++) patterns[i]=Scale(scales[i],frame.Width);
    }

    unsafe bool FillMask(Bitmap frame)
    {
        BitmapData data=frame.LockBits(new Rectangle(Point.Empty,frameSize),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        int count=0;
        try
        {
            int index=0;
            for (int y=0; y<frame.Height; y++)
            {
                byte* pixel=(byte*)data.Scan0+y*data.Stride;
                for (int x=0; x<frame.Width; x++,pixel+=3,index++)
                {
                    int g=pixel[1], b=pixel[0], r=pixel[2];
                    int difference=b-g;
                    byte match=g>=145 && b>=190 && g-r>=58 && difference>=20 && difference<=94 ? (byte)1 : (byte)0;
                    blue[index]=match;
                    count+=match;
                }
            }
        }
        finally {frame.UnlockBits(data);}
        return count>=minimumBlue;
    }

    double Score(Pattern pattern, int origin)
    {
        int[] probes=pattern.VestProbes;
        int missing=4-blue[origin+probes[0]]-blue[origin+probes[1]]
                     -blue[origin+probes[2]]-blue[origin+probes[3]];
        if (missing>3) return 0;
        for (int i=4; i<probes.Length; i++)
            if (blue[origin+probes[i]]==0 && ++missing>3) return 0;
        int filled=0;
        foreach (int offset in pattern.CrackProbes)
            if (blue[origin+offset]!=0 && ++filled>4) return 0;
        filled=0;
        foreach (int offset in pattern.Crack)
            if (blue[origin+offset]!=0 && ++filled>pattern.MaxFilled) return 0;
        missing=0;
        foreach (int offset in pattern.Vest)
            if (blue[origin+offset]==0 && ++missing>pattern.MaxMissing) return 0;
        return 1.0-(double)missing/pattern.Vest.Length;
    }

    void Search(Pattern pattern, Rectangle area, int step, ref double best, ref Rectangle location)
    {
        int left=Math.Max(0,area.Left), right=Math.Min(frameSize.Width-pattern.Width,area.Right-1);
        int top=Math.Max(0,area.Top), bottom=Math.Min(frameSize.Height-pattern.Height,area.Bottom-1);
        for (int y=top; y<=bottom; y+=step)
            for (int x=left; x<=right; x+=step)
            {
                double score=Score(pattern,y*frameSize.Width+x);
                if (score<=best) continue;
                best=score;
                location=new Rectangle(x,y,pattern.Width,pattern.Height);
                if (best>=.995) return;
            }
    }

    static Rectangle Around(Point point, int radius)
    { return new Rectangle(point.X-radius,point.Y-radius,radius*2+1,radius*2+1); }

    public double Find(Bitmap frame, Size viewport, Point roiOrigin, out Rectangle location)
    {
        location=Rectangle.Empty;
        Configure(frame.Size,viewport);
        if (!FillMask(frame)) return 0;
        double best=0;
        var expected=new Point((int)Math.Round((1039.0/1920)*viewport.Width)-roiOrigin.X,
                               (int)Math.Round((579.0/1080)*viewport.Height)-roiOrigin.Y);
        foreach (Pattern pattern in patterns)
        {
            if (last.X>=0) Search(pattern,Around(last,3),1,ref best,ref location);
            if (best<StrongScore) Search(pattern,Around(expected,4),1,ref best,ref location);
            if (best>=StrongScore) break;
        }
        if (best<HitScore)
        {
            foreach (Pattern pattern in patterns)
            {
                Search(pattern,new Rectangle(Point.Empty,frameSize),2,ref best,ref location);
                if (!location.IsEmpty) Search(pattern,Around(location.Location,2),1,ref best,ref location);
                if (best>=StrongScore) break;
            }
        }
        if (best>=HitScore) last=location.Location;
        return best;
    }
}


sealed class BattlePattern
{
    public readonly int Width, Height;
    public readonly int[] Positive, Negative;
    readonly int[] holes;
    readonly int[] anchors, antiAnchors;
    int cachedStride=-1;
    int[] positiveOffsets,negativeOffsets,holeOffsets,anchorOffsets,antiOffsets;
    public BattlePattern(bool[] ink, int w, int h)
    {
        Width = w; Height = h;
        var p = new List<int>(); var n = new List<int>();var core=new List<int>();
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            if (ink[y*w+x]) { if ((x+y)%2 == 0) p.Add(y*w+x); }
            else
            {
                if(x>w*.20 && x<w*.80 && y>h*.15 && y<h*.85 && (x+y)%2==0)
                {
                    bool touches=false;
                    for(int dy=-1;dy<=1 && !touches;dy++)for(int dx=-1;dx<=1;dx++)
                    {int nx=x+dx,ny=y+dy;if(nx>=0 && ny>=0 && nx<w && ny<h && ink[ny*w+nx]){touches=true;break;}}
                    if(!touches)core.Add(y*w+x);
                }
                // Exclude a two-pixel halo: anti-aliasing must not become a negative example.
                bool near = false;
                for (int dy=-2; dy<=2 && !near; dy++) for (int dx=-2; dx<=2; dx++)
                { int xx=x+dx, yy=y+dy; if(xx>=0 && yy>=0 && xx<w && yy<h && ink[yy*w+xx]) { near=true; break; } }
                if (!near && (x+y)%2 == 0) n.Add(y*w+x);
            }
        }
        Positive=p.ToArray(); Negative=n.ToArray();
        holes=core.ToArray();
        anchors=Pick(Positive,16); antiAnchors=Pick(Negative,16);
    }
    static int[] Pick(int[] a,int count)
    { int n=Math.Min(count,a.Length); int[] r=new int[n]; for(int i=0;i<n;i++) r[i]=a[i*a.Length/n]; return r; }
    int[] Offsets(int[] points,int stride)
    {int[] result=new int[points.Length];for(int i=0;i<points.Length;i++)result[i]=points[i]/Width*stride+points[i]%Width;return result;}
    static int Hit(byte[] image,int origin,int[] points,byte allowed)
    { int hit=0; foreach(int p in points) if((image[origin+p]&allowed)!=0) hit++; return hit; }
    public double Score(byte[] image,int stride,int ox,int oy,byte allowed=255)
    {
        if(Positive.Length<20 || Negative.Length<12) return 0;
        if(cachedStride!=stride)
        {positiveOffsets=Offsets(Positive,stride);negativeOffsets=Offsets(Negative,stride);holeOffsets=Offsets(holes,stride);anchorOffsets=Offsets(anchors,stride);antiOffsets=Offsets(antiAnchors,stride);cachedStride=stride;}
        int origin=oy*stride+ox;
        if(Hit(image,origin,anchorOffsets,allowed)<anchors.Length*0.65) return 0;
        if(Hit(image,origin,antiOffsets,allowed)>antiAnchors.Length*0.50) return 0;
        // The inner gaps distinguish broken armour from the intact vest; exterior background alone cannot do that.
        if(holes.Length>=12 && Hit(image,origin,holeOffsets,allowed)>holes.Length*.25) return 0;
        double on=(double)Hit(image,origin,positiveOffsets,allowed)/Positive.Length;
        if(on<0.78) return 0;
        double off=(double)Hit(image,origin,negativeOffsets,allowed)/Negative.Length;
        if(off>0.30) return 0;
        return on*(1.0-off*0.5);
    }
}

static class BattleVision
{
    public static bool Yellow(int r,int g,int b)
    {
        return r>=215 && g>=215 && b>=105 && b<=242 && r-b>=12 && g-b>=12 && Math.Abs(r-g)<=24;
    }
    static bool KnockWhite(int r,int g,int b)
    {int low=Math.Min(r,Math.Min(g,b)),high=Math.Max(r,Math.Max(g,b));return low>=135 && r*299+g*587+b*114>=145000 && high-low<=90;}
    public static unsafe byte[] Mask(Bitmap b,bool yellow)
    {
        int w=b.Width,h=b.Height; byte[] result=new byte[w*h];
        BitmapData d=b.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            byte* p=(byte*)d.Scan0;
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
            {
                byte* q=p+y*d.Stride+x*3;int rr=q[2],g=q[1],bb=q[0];
                if(yellow)
                {bool white=rr>=235 && g>=235 && bb>=220 && Math.Max(rr,Math.Max(g,bb))-Math.Min(rr,Math.Min(g,bb))<=24;result[y*w+x]=Yellow(rr,g,bb)?(byte)1:white?(byte)2:(byte)0;}
                else result[y*w+x]=(byte)((rr*299+g*587+bb*114>=180000?1:0)|(KnockWhite(rr,g,bb)?2:0));
            }
        }
        finally { b.UnlockBits(d); }
        return result;
    }
    public static BattlePattern Pattern(Bitmap b,bool yellow,double scale)
    {
        byte[] mask=Mask(b,yellow);
        if(!yellow)for(int y=0;y<b.Height;y++)for(int x=0;x<b.Width;x++){Color c=b.GetPixel(x,y);mask[y*b.Width+x]=(byte)(c.R*299+c.G*587+c.B*114>=180000?1:0);}
        int w=Math.Max(8,(int)Math.Round(b.Width*scale)),h=Math.Max(8,(int)Math.Round(b.Height*scale)); bool[] ink=new bool[w*h];
        for(int y=0;y<h;y++) for(int x=0;x<w;x++) ink[y*w+x]=(mask[Math.Min(b.Height-1,(int)(y/scale))*b.Width+Math.Min(b.Width-1,(int)(x/scale))]&1)!=0;
        return new BattlePattern(ink,w,h);
    }
    public static double Find(Bitmap b,bool yellow,BattlePattern[] patterns,Rectangle search,int step,out int bx,out int by,out int size)
    {
        bx=by=size=0; if(b==null || patterns==null) return 0;
        return FindMask(Mask(b,yellow),b.Width,b.Height,patterns,search,step,out bx,out by,out size);
    }
    // The caller owns this mask for one captured frame only. Never reuse it across frames.
    public static double FindMask(byte[] mask,int width,int height,BattlePattern[] patterns,Rectangle search,int step,out int bx,out int by,out int size)
    {
        bx=by=size=0; if(mask==null || patterns==null) return 0;
        double best=0;
        foreach(BattlePattern t in patterns)
        {
            int x0=Math.Max(0,search.Left),y0=Math.Max(0,search.Top),x1=Math.Min(width-t.Width,search.Right),y1=Math.Min(height-t.Height,search.Bottom);
            if(x1<x0 || y1<y0) continue;
            for(int y=y0;y<=y1;y+=step) for(int x=x0;x<=x1;x+=step)
            {
                double sc=t.Score(mask,width,x,y);
                if(sc<.95)sc=Math.Max(sc,t.Score(mask,width,x,y,1));
                if(sc>best) { best=sc;bx=x;by=y;size=t.Width; }
            }
        }
        // Refine the winning coarse location without allowing a clipped template to score.
        if(step>1 && best>.55)
        foreach(BattlePattern t in patterns)
        {
            int cx=bx,cy=by;
            for(int y=Math.Max(search.Top,cy-step+1);y<=Math.Min(height-t.Height,cy+step-1);y++)
            for(int x=Math.Max(search.Left,cx-step+1);x<=Math.Min(width-t.Width,cx+step-1);x++)
            {
                if(x<0 || y<0 || x>search.Right || y>search.Bottom) continue;
                double sc=t.Score(mask,width,x,y);if(sc<.95)sc=Math.Max(sc,t.Score(mask,width,x,y,1));if(sc>best) {best=sc;bx=x;by=y;size=t.Width;}
            }
        }
        return best;
    }
    public static unsafe bool Marker(Bitmap b,int[] counts,out int outside,out int center,out double quality)
    {
        outside=center=0; quality=0; if(b==null) return false;
        double[] sx=new double[4],sy=new double[4],xx=new double[4],yy=new double[4],xy=new double[4];
        Array.Clear(counts,0,4); int w=b.Width,h=b.Height; double area=w*h/14400.0;
        BitmapData d=b.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            byte* p=(byte*)d.Scan0;
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
            {
                byte* q=p+y*d.Stride+x*3; if(q[2]<150 || q[2]-q[1]<55 || q[2]-q[0]<55) continue;
                double dx=(x-w/2.0)*120/w,dy=(y-h/2.0)*120/h,ax=Math.Abs(dx),ay=Math.Abs(dy);
                if(ax<=10 && ay<=10) {center++;continue;}
                if(Math.Max(ax,ay)<14 || Math.Max(ax,ay)>52) continue;
                if(ax<14 || ay<14 || ax>50 || ay>50) {outside++;continue;}
                int k=(dy<0?0:2)+(dx>0?1:0); counts[k]++; sx[k]+=ax;sy[k]+=ay;xx[k]+=ax*ax;yy[k]+=ay*ay;xy[k]+=ax*ay;
            }
        }
        finally {b.UnlockBits(d);}
        int min=int.MaxValue,max=0,total=0,strong=0; double minCorrelation=1;
        for(int k=0;k<4;k++)
        {
            int n=counts[k]; min=Math.Min(min,n);max=Math.Max(max,n);total+=n;
            if(n<Math.Max(4,6*area)) return false;
            double vx=xx[k]-sx[k]*sx[k]/n,vy=yy[k]-sy[k]*sy[k]/n,cov=xy[k]-sx[k]*sy[k]/n;
            if(vx<=0 || vy<=0) return false;
            double corr=cov/Math.Sqrt(vx*vy);minCorrelation=Math.Min(minCorrelation,corr);
            // Four solid rectangles have zero covariance and are rejected.
            if(Math.Abs(sx[k]-sy[k])/n>12) return false;
            if(n>=Math.Max(12,24*area) && corr>=.45)strong++;
            else if(n>=Math.Max(8,12*area) && corr<.25)return false;
        }
        quality=minCorrelation;
        return strong>=3 && max<=min*(strong==4?8.0:40.0) && center<=Math.Max(18,30*area) && outside<=Math.Max(60*area,total*.28);
    }
}

// Time based confirmation is independent of how often the loop re-reads a capture.
// BR personal elimination: white skull and victim text on a continuous red
// plate. The shorter knock chip has a crawling figure and no elimination count.
struct BattleBanner
{
    public bool Plate;
    public bool Confirmed;
}
static class BattleEliminationVision
{
    unsafe struct View
    {
        public byte* Start;
        public int Stride,Width,Height;
        public double Sx,Sy;
        public byte* At(int x,int y)
        {
            int ix=Math.Min(Width-1,(int)(x*Sx+.5)),iy=Math.Min(Height-1,(int)(y*Sy+.5));
            return Start+iy*Stride+ix*3;
        }
        public bool White(int x,int y)
        {
            byte* p=At(x,y);
            return p[0]>=146 && p[1]>=150 && p[2]>=180 && p[2]-Math.Min(p[0],p[1])<85;
        }
        public bool Red(int x,int y)
        {
            byte* p=At(x,y);
            return p[2]>=143 && p[2]-Math.Max(p[0],p[1])>=50 && Math.Abs(p[1]-p[0])<=40;
        }
    }
    static unsafe BattleBanner Find(View v)
    {
        int w=(int)(v.Width/v.Sx),h=(int)(v.Height/v.Sy);
        BattleBanner result=new BattleBanner();
        // The long coloured strip is visible earlier than its glyph. It can
        // maintain the same event during animation; it cannot authorize a kill.
        for(int y=12;y<h-12 && !result.Plate;y+=3)
            for(int x=2;x<w-76 && !result.Plate;x+=4)
            {
                if(!v.Red(x,y) || !v.Red(x+72,y))continue;
                int n=0;
                for(int k=0;k<=72;k+=6)if(v.Red(x+k,y) && v.Red(x+k,y+4))n++;
                if(n>=10 && (!v.Red(x+12,y-12) || !v.Red(x+12,y+12)))result.Plate=true;
            }
        if(!result.Plate)return result;
        for(int y=10;y<h-35;y++)
        for(int x=18;x<w-48;x++)
        {
            if(!v.White(x,y) || !v.Red(x-16,y) || !v.Red(x+18,y) || !v.Red(x+35,y) ||
                !v.White(x-4,y-4) || !v.White(x+4,y-4) || !v.White(x,y+7) ||
                !v.Red(x-5,y+2) || !v.Red(x+4,y+2) ||
                !v.Red(x-8,y+7) || !v.Red(x+8,y+7))continue;
            int ink=0;
            for(int u=x+36;u<Math.Min(w,x+101);u++)
                for(int j=-6;j<=7;j+=2)if(v.White(u,y+j))ink++;
            if(ink<10)continue;
            // The decimal count is isolated from the two label glyphs.
            int top=y+23;
            for(int begin=x+12;begin<w-31;begin++)
            {
                bool empty=true;
                for(int j=0;j<12 && empty;j++)empty=!v.White(begin-1,top+j);
                if(!empty)continue;
                int end=begin;
                for(;end<Math.Min(begin+18,w-27);end++)
                {
                    bool lit=false;
                    for(int j=0;j<12;j++)
                        if(v.White(end,top+j)){lit=true;break;}
                    if(!lit)break;
                }
                if(end-begin<4 || end-begin>17)continue;
                int labelInk=0,occupied=0;
                for(int u=end+4;u<end+26;u++)
                {
                    int n=0;for(int j=0;j<12;j+=2)if(v.White(u,top+j))n++;
                    labelInk+=n;if(n>0)occupied++;
                }
                if(occupied>=12 && labelInk>=30){result.Confirmed=true;return result;}
            }
        }
        return result;
    }
    public static unsafe BattleBanner Read(Bitmap image,Size viewport)
    {
        if(image==null || viewport.Width<=0 || viewport.Height<=0)return new BattleBanner();
        var data=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            double sy=viewport.Height/1080.0,sx=viewport.Width/1920.0;
            var v=new View{Start=(byte*)data.Scan0,Stride=data.Stride,Width=image.Width,Height=image.Height,Sx=sy,Sy=sy};
            BattleBanner key=Find(v);
            if(!key.Confirmed && Math.Abs(sx-sy)>sy*.06){v.Sx=sx;BattleBanner alt=Find(v);alt.Plate|=key.Plate;key=alt;}
            return key;
        }
        finally{image.UnlockBits(data);}
    }
}

sealed class BattleKillDecision
{
    readonly ReticlePriority priority=new ReticlePriority();
    readonly MpMarkerLatch marker=new MpMarkerLatch();
    readonly int[] arms=new int[4];
    bool baseline=true,consumed,redWithoutRow;
    int previousTick,firstRow,lastRow,redAt;
    bool plate;
    public string Source {get{return priority.Source;}}
    public void Reset()
    {
        priority.Reset();marker.Reset(0,false);baseline=true;plate=false;
        consumed=redWithoutRow=false;
    }
    public int Observe(Bitmap center,BattleBanner banner,int now,int armMinimum,int centerMaximum,int confirmations,int rearmMs)
    {
        if(center==null){Reset();return 0;}
        if(!baseline && unchecked(now-previousTick)>rearmMs+120)Reset();
        previousTick=now;
        if(baseline)
        {
            marker.Reset(now,false);plate=banner.Plate;firstRow=lastRow=now;
            consumed=plate;baseline=false;
        }
        if(banner.Plate)
        {
            if(!plate)
            {
                plate=true;firstRow=now;
                consumed=redWithoutRow && unchecked(now-redAt)<=240;
                if(consumed)redWithoutRow=false;
            }
            lastRow=now;
        }
        else if(plate && unchecked(now-lastRow)>120){plate=false;consumed=false;}
        if(!banner.Confirmed)firstRow=now;
        bool mint;
        bool head=HeadshotMarkerVision.Scan(center,out mint);
        bool recentMint=marker.TrackMintSight(mint,now);
        head|=!head && HeadshotMarkerVision.OutlinedWideMarker(center,recentMint);
        int mid=0;bool visible=false;
        bool body=!head && MultiplayerVision.MarkerWithContinuation(center,armMinimum,centerMaximum,arms,out mid,
            marker.CheckContinuation(now),out visible);
        bool supplemental=!head && !body && mint && AimMarkerVision.Marker(center,armMinimum,centerMaximum,arms,out mid);
        bool accepted=marker.Observe(head||body||supplemental,visible,now,confirmations,rearmMs,supplemental);
        int specialized=recentMint && accepted?
            ((head||HeadshotMarkerVision.WideMarkerAfterKill(center,recentMint))?2:1):0;
        if(specialized!=0)specialized=ReticleGeometry.RefineConfirmedType(center,specialized);
        bool color;int profile;double bodyFit,headFit;
        int shape=ReticleGeometry.Classify(center,out color,out profile,out bodyFit,out headFit);
        if(recentMint)shape=0;
        if(shape==0 && specialized==0)
        {
            // Preserve the native BR four-arm rendering as primary evidence.
            int outside;double quality;
            if(BattleVision.Marker(center,arms,out outside,out mid,out quality))
                shape=ReticleGeometry.RefineConfirmedType(center,1);
        }
        bool neutral=!color && specialized==0 && priority.CheckNeutral(now) && ReticleGeometry.HasNeutralMarker(center);
        bool feed=banner.Confirmed && !consumed && unchecked(now-firstRow)>=34;
        int cue=priority.ObserveBattle(shape,now,feed,specialized,color,neutral);
        if(cue!=0)
        {
            bool fromRow=Source=="本人淘汰栏";
            if(!fromRow)
            {
                // The generic BR elimination skull carries no headshot information.
                cue=ReticleGeometry.ResolveType(cue,profile,false);
                redAt=now;redWithoutRow=true;
            }
            if(plate){consumed=true;}
        }
        return cue;
    }
}

sealed class BattleLatch
{
    bool fired,candidate; int first,lastSeen,lastFire,lastObservation; long lastSequence=-1;
    public void Reset() {fired=candidate=false;first=lastSeen=lastFire=lastObservation=0;lastSequence=-1;}
    public void ResetCandidate() {candidate=false;}
    public bool IsFired { get { return fired; } }
    public bool Observe(bool hit,int now,long sequence,int confirmMs,int goneMs,int minGap)
    {
        if(sequence==lastSequence) return false; lastSequence=sequence;
        if(!hit)
        {candidate=false;if(fired && unchecked(now-lastSeen)>=goneMs) fired=false;return false;}
        lastSeen=now;
        if(fired) return false;
        if(!candidate || unchecked(now-lastObservation)>150) {candidate=true;first=now;lastObservation=now;return false;}
        lastObservation=now;
        if(unchecked(now-first)<confirmMs || (lastFire!=0 && unchecked(now-lastFire)<minGap)) return false;
        fired=true;candidate=false;lastFire=now;return true;
    }
    public bool ObserveAdaptive(bool hit,bool strong,int now,long sequence,int confirmMs,int goneMs,int minGap)
    {
        if(strong && hit && sequence!=lastSequence && !fired && (lastFire==0 || unchecked(now-lastFire)>=minGap))
        {lastSequence=sequence;lastSeen=lastObservation=lastFire=now;fired=true;candidate=false;return true;}
        return Observe(hit,now,sequence,confirmMs,goneMs,minGap);
    }
}

partial class KillSoundApp
{
    bool battleForegroundOnly=true;
    int battleReferenceW=2560,battleReferenceH=1440;
    Rectangle battleBounds=Rectangle.Empty,battleArmorRect,battleKnockRect;
    IntPtr battleWindow=IntPtr.Zero;
    int battleBindAt,battleStatAt,battleLastWarning;
    int battleResetRequested;
    long battleSequence;
    Bitmap battleArmorBuf; Graphics battleArmorG;
    Bitmap battleKnockBuf; Graphics battleKnockG;
    bool battleKnockFrameCaptured,battleKillBannerCaptured;
    readonly HudKnockDetector battleKnockDetector=new HudKnockDetector();
    readonly HudKnockLatch battleKnockLatch=new HudKnockLatch();
    BlueArmorDetector blueArmorDetector;
    bool battleArmorFrameCaptured, battleArmorNeedsBaseline=true;
    readonly BattleKillDecision battleKills=new BattleKillDecision();
    readonly BattleLatch battleArmorLatch=new BattleLatch();
    int battleArmorX,battleArmorY;
    long battleCaptureSum,battleArmorSum,battleKnockSum;
    bool battleWasActive;
    long battleCycleSum,battleCycleN,battleCycleMax;
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);

    bool BattleAllowed()
    {
        if(calibrationEditing || !enabled || gameMode!=1) return false;
        if(!battleForegroundOnly)
        {battleBounds=brViewport.Observe(IntPtr.Zero,Screen.PrimaryScreen.Bounds);return true;}
        IntPtr active=GetForegroundWindow();
        if(active==IntPtr.Zero || IsIconic(active)) return false;
        int now=Environment.TickCount;
        if(active==battleWindow && unchecked(now-battleBindAt)<100) return battleBounds.Width>=640;
        battleBindAt=now; battleWindow=active;
        StringBuilder cls=new StringBuilder(128);GetClassName(active,cls,128);
        if(cls.ToString().IndexOf("UnityWndClass",StringComparison.OrdinalIgnoreCase)<0)
        {
            battleBounds=Rectangle.Empty;
            if(unchecked(now-battleLastWarning)>15000)
            {battleLastWarning=now;Log("[战场v10] 未处于前台游戏窗口，已暂停战场触发（窗口类="+cls+")。游戏窗口类不同时可在测试版 config.ini 配置 战场仅游戏前台=0 排查。");}
            return false;
        }
        RECT r; POINT origin=new POINT();
        if(!GetClientRect(active,out r) || !ClientToScreen(active,ref origin)) return false;
        Rectangle bounds=new Rectangle(origin.X,origin.Y,r.Right-r.Left,r.Bottom-r.Top);
        Rectangle visible=Rectangle.Intersect(bounds,SystemInformation.VirtualScreen);
        if(bounds.Width<640 || bounds.Height<480 || visible!=bounds) return false;
        battleBounds=brViewport.Observe(active,bounds);return true;
    }
    Rectangle BattleRect(int x,int y,int w,int h)
    {
        Rectangle bounds=battleBounds.IsEmpty?Screen.PrimaryScreen.Bounds:battleBounds;
        double sx=(double)bounds.Width/battleReferenceW,sy=(double)bounds.Height/battleReferenceH;
        return new Rectangle(bounds.X+(int)Math.Round(x*sx),bounds.Y+(int)Math.Round(y*sy),Math.Max(1,(int)Math.Round(w*sx)),Math.Max(1,(int)Math.Round(h*sy)));
    }

Rectangle BattleMarkRect(){return CalResolve(1,"mark",CalOriginalBattleMarkRect());}


    void ResetBattleState(bool resetArmor=true)
    {
        if(resetArmor)battleKills.Reset();
        if(resetArmor)
        {
            battleKnockLatch.Reset();
            if(battleKnockAudio!=null)battleKnockAudio.Cancel();
        }
        if(battleKillAudio!=null)battleKillAudio.Cancel();
        if(battleHeadAudio!=null)battleHeadAudio.Cancel();
        markShown=false;
        if (resetArmor)
        {
            battleArmorLatch.Reset();
            battleArmorNeedsBaseline=true;
            iconPresent=false;
            if(blueArmorDetector!=null)blueArmorDetector.ClearLocation();
            if(battleArmorAudio!=null)battleArmorAudio.Cancel();
        }
        else
        {
            // An unreadable frame is missing information; avoid replaying an icon that is still on screen.
            battleArmorLatch.ResetCandidate();
        }
    }

    bool BattleCapture()
    {
        battleKillBannerCaptured=false;
        battleArmorFrameCaptured=battleKnockFrameCaptured=false;
        Rectangle mr=BattleMarkRect();
        battleArmorRect=CalArmorRect();
        battleKnockRect=CalKnockRect();
        Rectangle u=mr;
        bool captureKnock=!String.IsNullOrEmpty(knockSound) && battleKnockRect.Width>0 &&
            battleKnockRect.Height>0 && battleBounds.Contains(battleKnockRect);
        bool captureKillBanner=battleKnockRect.Width>0 && battleKnockRect.Height>0 && battleBounds.Contains(battleKnockRect);
        if(captureKillBanner)u=Rectangle.Union(u,battleKnockRect);
        bool captureArmor=iconEnabled && battleArmorRect.Width>0 && battleArmorRect.Height>0 && battleBounds.Contains(battleArmorRect);
        if(captureArmor)u=Rectangle.Union(u,battleArmorRect);
        if(Rectangle.Intersect(u,battleBounds)!=u)return false;
        mergeSw.Restart();
        try
        {
            if(mergeBuf==null || mergeBuf.Width!=u.Width || mergeBuf.Height!=u.Height)
            {if(mergeG!=null)mergeG.Dispose();if(mergeBuf!=null)mergeBuf.Dispose();mergeBuf=new Bitmap(u.Width,u.Height,PixelFormat.Format24bppRgb);mergeG=Graphics.FromImage(mergeBuf);}
            // Only this call captures the battle kill/knock/armour channels. Do not recapture a large union and then recapture its parts.
            mergeG.CopyFromScreen(u.X,u.Y,0,0,u.Size,CopyPixelOperation.SourceCopy);
            mergeRect=u;
            lock(bufLock)
            {
                if(CalHas(1,"mark")){Rectangle original=CalOriginalBattleMarkRect();CopyNormalized(mergeBuf,u,mr,original.Width,original.Height,ref markBuf,ref markG);}
                else CopyInto(mergeBuf,mr,ref markBuf,ref markG);
                if(captureKillBanner)
                {
                    CopyInto(mergeBuf,battleKnockRect,ref battleKnockBuf,ref battleKnockG);
                    battleKnockFrameCaptured=captureKnock;
                    battleKillBannerCaptured=true;
                }
                if(captureArmor)
                {
                    CopyInto(mergeBuf,battleArmorRect,ref battleArmorBuf,ref battleArmorG);
                    battleArmorFrameCaptured=true;
                }
            }
            lastMergeMs=(int)mergeSw.ElapsedMilliseconds;mergeSeqPublished=++mergeSeq;battleSequence++;return true;
        }
        catch(Exception ex)
        {
            if(unchecked(Environment.TickCount-battleLastWarning)>3000)
            {battleLastWarning=Environment.TickCount;Log("[战场v10] 本次抓屏失败，未使用旧帧触发："+ex.Message);}
            return false;
        }
    }
    void BattleTickWorker()
    {
        if(System.Threading.Interlocked.Exchange(ref battleResetRequested,0)!=0) ResetBattleState();
        if(!BattleAllowed())
        {if(battleWasActive){ResetBattleState();battleWasActive=false;}return;}
        if(!battleWasActive){ResetBattleState();battleWasActive=true;}
        var sw=System.Diagnostics.Stopwatch.StartNew();
        if(battleArmorAudio!=null)battleArmorAudio.Update(iconSound,iconVol);
        battleFrameAt=System.Diagnostics.Stopwatch.GetTimestamp();
        if(!BattleCapture()){ResetBattleState(false);return;}
        int now=Environment.TickCount;
        long knockStarted=System.Diagnostics.Stopwatch.GetTimestamp();
        if(battleKnockFrameCaptured)BattleKnockTick(now);
        battleKnockSum+=(System.Diagnostics.Stopwatch.GetTimestamp()-knockStarted)*1000/System.Diagnostics.Stopwatch.Frequency;
        var armorStage=System.Diagnostics.Stopwatch.StartNew();
        if (battleArmorFrameCaptured || !iconEnabled) BattleArmorTick(now);
        else battleArmorLatch.ResetCandidate();
        battleArmorSum+=armorStage.ElapsedMilliseconds;
        BattleBanner banner=battleKillBannerCaptured?BattleEliminationVision.Read(battleKnockBuf,battleBounds.Size):new BattleBanner();
        int kill=battleKills.Observe(markBuf,banner,now,MARK_ARM_MIN,MARK_CENTER_MAX,MARK_CONFIRM,MARK_REARM_MS);
        markShown=kill!=0 && battleKills.Source!="本人淘汰栏";
        if(kill!=0 && BattleAllowed() && System.Threading.Volatile.Read(ref battleResetRequested)==0)
        {
            bool headshot=kill==2;
            string file=headshot?brHeadshotSound:brKillSound;
            string label=headshot?"战场爆头击杀":"战场普通击杀";
            bool fromRow=battleKills.Source=="本人淘汰栏";
            string reason=label+"（"+battleKills.Source+"）";
            lastMarkFireAt=lastKillAtMs=lastTrigger=playedAtMs=now;
            PlaySoundFile(file,label,headshot?brHeadshotVolume:brKillVol);
            Log("[战场击杀] "+reason+" 节拍="+now);
            Bitmap snap=markBuf==null?null:(Bitmap)markBuf.Clone();
            UiPost(delegate {if(gameMode==1)OnMarkFire(now,snap,true,reason,false,file,fromRow);else if(snap!=null)snap.Dispose();});
        }
        battleCaptureSum+=lastMergeMs;
        long spent=sw.ElapsedMilliseconds;battleCycleSum+=spent;battleCycleN++;battleCycleMax=Math.Max(battleCycleMax,spent);
        if(unchecked(now-battleStatAt)>10000)
        {battleStatAt=now;Log("[战场v10.1] 检测平均="+((double)battleCycleSum/Math.Max(1,battleCycleN)).ToString("0.0")+"ms 最大="+battleCycleMax+"ms；抓屏="+((double)battleCaptureSum/Math.Max(1,battleCycleN)).ToString("0.0")+"ms 破甲="+((double)battleArmorSum/Math.Max(1,battleCycleN)).ToString("0.0")+"ms 击倒="+((double)battleKnockSum/Math.Max(1,battleCycleN)).ToString("0.0")+"ms；红叉优先，个人淘汰栏兜底。");battleCycleSum=battleCycleN=battleCycleMax=battleCaptureSum=battleArmorSum=battleKnockSum=0;}
    }
    void BattleArmorTick(int now)
    {
        if (!iconEnabled || battleArmorBuf==null)
        {
            battleArmorLatch.Reset();
            battleArmorNeedsBaseline=true;
            iconPresent=false;
            return;
        }
        if (blueArmorDetector==null) blueArmorDetector=new BlueArmorDetector();
        Size viewport=battleBounds.IsEmpty?new Size(battleReferenceW,battleReferenceH):battleBounds.Size;
        Point origin=new Point(battleArmorRect.X-battleBounds.X,battleArmorRect.Y-battleBounds.Y);
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        Rectangle location;
        double score=blueArmorDetector.Find(battleArmorBuf,viewport,origin,out location);
        lastIconScanMs=(System.Diagnostics.Stopwatch.GetTimestamp()-started)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        bool hit=score>=BlueArmorDetector.HitScore;
        bool visible=hit || (battleArmorLatch.IsFired && score>=BlueArmorDetector.HoldScore);
        if (hit)
        {
            if (lastIconScan!=0 && (Math.Abs(location.X-battleArmorX)>24 || Math.Abs(location.Y-battleArmorY)>24))
                battleArmorLatch.ResetCandidate();
            battleArmorX=location.X;
            battleArmorY=location.Y;
        }
        lastIconScan=now;
        lastIconScore=score;
        lastIconPosX=battleArmorRect.X+location.X;
        lastIconPosY=battleArmorRect.Y+location.Y;
        iconPresent=visible;
        if (battleArmorNeedsBaseline)
        {
            battleArmorNeedsBaseline=false;
            if (hit)
            {
                battleArmorLatch.ObserveAdaptive(true,true,now,battleSequence,10,180,180);
                return;
            }
        }
        int absence=Math.Max(160,Math.Min(400,ICON_GONE_MS));
        if (battleArmorLatch.ObserveAdaptive(visible,score>=BlueArmorDetector.StrongScore,now,battleSequence,10,absence,Math.Max(160,ICON_MIN_GAP_MS)) && BattleAllowed())
        {
            lastIconPlay=now;
            iconTriggerCount++;
            BattlePlayArmor();
            Log("[战场破甲] #"+iconTriggerCount+" 浅蓝裂甲；形状="+score.ToString("0.000")+" 位置="+lastIconPosX+","+lastIconPosY+"（"+(score>=BlueArmorDetector.StrongScore?"高置信即时触发":"短时确认")+"）");
        }
    }

    void BattleKnockTick(int now)
    {
        Point origin=new Point(battleKnockRect.X-battleBounds.X,battleKnockRect.Y-battleBounds.Y);
        HudKnockMatch match=battleKnockDetector.Scan(battleKnockBuf,battleBounds.Size,origin);
        if(!battleKnockLatch.Observe(match,now) || !BattleAllowed())return;

        long detected=System.Diagnostics.Stopwatch.GetTimestamp();
        knockCount++;
        PlaySoundFile(knockSound,"击倒音效",knockVol);
        lastHudKnockTime=DateTime.Now.ToString("HH:mm:ss.fff");
        double elapsed=(detected-battleFrameAt)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        Log("[战场击倒] #"+knockCount+" 红底小人；形状="+match.Score.ToString("F2")+" 位置=("+
            (match.Location.X+battleKnockRect.X)+","+(match.Location.Y+battleKnockRect.Y)+") 抓屏至识别="+elapsed.ToString("F2")+"ms。");
    }
}

sealed class BattleWavCache : IDisposable
{
    internal sealed class Entry
    {
        public byte[] Data; public GCHandle Pin; public string Stamp; public int LastCheck,LastUse,DurationMs,Peak;
    }
    readonly object sync=new object();
    readonly Dictionary<string,Entry> entries=new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
    [DllImport("winmm.dll",EntryPoint="PlaySoundW",CharSet=CharSet.Unicode)]
    static extern bool PlayMemory(IntPtr memory,IntPtr module,uint flags);
    public Entry Prepare(string file,int volume)
    {
        if(string.IsNullOrEmpty(file) || !file.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))return null;
        string key=Path.GetFullPath(file)+"|"+volume;int now=Environment.TickCount;
        lock(sync)
        {
            Entry e;
            entries.TryGetValue(key,out e);
            FileInfo fi=new FileInfo(file);if(!fi.Exists)return null;
            string stamp=fi.Length+"|"+fi.LastWriteTimeUtc.Ticks;
            if(e!=null && e.Stamp==stamp){e.LastCheck=e.LastUse=now;return e;}
            // Use a new buffer when the file changes; the previous pinned buffer stays alive until no playback can need it.
            byte[] data=File.ReadAllBytes(file);
            if(data.Length<44 || Encoding.ASCII.GetString(data,0,4)!="RIFF" || Encoding.ASCII.GetString(data,8,4)!="WAVE")return null;
            int off=-1,len=0,bits=0,format=0,bytesPerSecond=0;
            for(int p=12;p+8<=data.Length;)
            {
                int size=BitConverter.ToInt32(data,p+4);if(size<0 || (long)p+8+size>data.Length)return null;
                string id=Encoding.ASCII.GetString(data,p,4);
                if(id=="fmt " && size>=16){format=BitConverter.ToInt16(data,p+8);bytesPerSecond=BitConverter.ToInt32(data,p+16);bits=BitConverter.ToInt16(data,p+22);}
                if(id=="data"){off=p+8;len=size;}
                long next=(long)p+8+size+(size&1);if(next>int.MaxValue)break;p=(int)next;
            }
            if(off<0 || len<=0 || format!=1 || (bits!=8 && bits!=16) || bytesPerSecond<=0)return null;
            int peak=0;double gain=Math.Max(0,Math.Min(100,volume))/100.0;
            if(bits==16)
            for(int i=off;i+1<off+len;i+=2)
            {int sample=(short)(data[i]|data[i+1]<<8);int v=(int)(sample*gain);data[i]=(byte)v;data[i+1]=(byte)(v>>8);peak=Math.Max(peak,Math.Abs(v));}
            else for(int i=off;i<off+len;i++){int v=(int)((data[i]-128)*gain);data[i]=(byte)(v+128);peak=Math.Max(peak,Math.Abs(v)*256);}
            Entry prepared=new Entry{Data=data,Pin=GCHandle.Alloc(data,GCHandleType.Pinned),Stamp=stamp,LastCheck=now,LastUse=now,DurationMs=(int)Math.Min(int.MaxValue,(long)len*1000/bytesPerSecond),Peak=peak};
            if(e!=null)entries[key+"|retired|"+now]=e;
            entries[key]=prepared;Prune(now);return prepared;
        }
    }
    public bool Play(string file,int volume,out int peak)
    {
        lock(sync)
        {
            Entry e=Prepare(file,volume);peak=e==null?-1:e.Peak;
            if(e==null)return false;
            e.LastUse=Environment.TickCount;
            return PlayMemory(e.Pin.AddrOfPinnedObject(),IntPtr.Zero,0x0001|0x0004|0x0002);
        }
    }
    void Prune(int now)
    {
        if(entries.Count<=16)return;
        var remove=new List<string>();
        foreach(var pair in entries)
        {if(unchecked(now-pair.Value.LastUse)>Math.Max(10000,pair.Value.DurationMs+1000))remove.Add(pair.Key);}
        foreach(string key in remove){Entry e=entries[key];if(e.Pin.IsAllocated)e.Pin.Free();entries.Remove(key);}
    }
    public void Dispose()
    {lock(sync){foreach(Entry e in entries.Values)if(e.Pin.IsAllocated)e.Pin.Free();entries.Clear();}}
}

partial class KillSoundApp
{
    readonly BattleWavCache battleWavs=new BattleWavCache();
    int battleWarmQueued;
    ArmorAudio battleArmorAudio;
    long battleFrameAt;
    void BattleWarmSounds()
    {
        if(battleArmorAudio==null)battleArmorAudio=new ArmorAudio(Log);
        battleArmorAudio.Update(iconSound,iconVol);
        if(System.Threading.Interlocked.Exchange(ref battleWarmQueued,1)!=0)return;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string[] paths={mpKillSound,brKillSound,knockSound,iconSound,mpHeadshotSound,brHeadshotSound};
                int[] volumes={mpKillVol,brKillVol,knockVol,iconVol,mpHeadshotVolume,brHeadshotVolume};
                for(int i=0;i<paths.Length;i++)
                {try{battleWavs.Prepare(paths[i],volumes[i]);}catch(Exception ex){Log("[预载音效] "+ex.Message);}}
                if(mpKillSoundMode==1)for(int i=0;i<5;i++)
                {try{battleWavs.Prepare(mpProgressSounds[i],mpProgressVolumes[i]);}catch(Exception ex){Log("[进阶预载] "+ex.Message);}}
            }
            finally{System.Threading.Interlocked.Exchange(ref battleWarmQueued,0);}
        });
    }
}

// Persistent, shared-mode audio for armour only. All game/vision gates stay in the caller.
sealed partial class ArmorAudio : IDisposable
{
    internal sealed class Clip
    {
        public string Path,Stamp; public int Volume; public float[] Samples;
    }
    sealed class Request { public string Path; public int Volume; }
    sealed class Cue {public Clip Audio;public int CancelVersion;public long At;public float Gain=1f;}
    public const int MaxLiveVolume=200;
    readonly bool volumeAtPlayback;
    volatile Request requested;
    volatile Clip prepared;
    Cue pending;
    volatile bool running=true,ready;
    volatile bool reopen;
    volatile string activeOutputId;
    readonly System.Threading.AutoResetEvent changed=new System.Threading.AutoResetEvent(false);
    readonly Action<string> log;
    readonly System.Threading.Thread renderThread,loadThread;
    int sampleRate,channels;
    public volatile int PeriodFrames,BufferFrames,Rate;
    public volatile string Mode="starting";
    public long SubmittedAt,SubmittedRequest;
    public bool Ready {get{return ready && (prepared!=null || bankPrepared!=null && bankPrepared.Length>0);}}
    public ArmorAudio(Action<string> logger):this(logger,false){}
    public ArmorAudio(Action<string> logger,bool volumeAtPlayback)
    {
        log=logger;this.volumeAtPlayback=volumeAtPlayback;
        renderThread=new System.Threading.Thread(RenderLoop); renderThread.IsBackground=true;renderThread.Name="破甲低延迟音频";
        renderThread.SetApartmentState(System.Threading.ApartmentState.MTA);
        loadThread=new System.Threading.Thread(LoadLoop);loadThread.IsBackground=true;loadThread.Name="破甲音频预载";
        loadThread.SetApartmentState(System.Threading.ApartmentState.MTA);
        renderThread.Start();loadThread.Start();
    }
    public void Update(string path,int volume)
    {
        // The medal stream keeps a unity-gain clip so adjustments never invalidate the preload.
        if(volumeAtPlayback)volume=100;
        bool hadBank=bankRequested!=null;bankRequested=null;bankPrepared=null;
        Request r=requested;
        if(!hadBank && r!=null && string.Equals(r.Path,path,StringComparison.OrdinalIgnoreCase) && r.Volume==volume)return;
        requested=new Request{Path=path,Volume=volume};changed.Set();
    }
    public bool TryPlay(string path,int volume)
    {
        if(bankRequested!=null)return TryPlayBank(path,volume);
        Clip c=prepared;
        if(!ready || c==null || (!volumeAtPlayback && c.Volume!=volume) || !string.Equals(path,c.Path,StringComparison.OrdinalIgnoreCase))return false;
        float gain=volumeAtPlayback?Math.Max(0,Math.Min(MaxLiveVolume,volume))/100f:1f;
        Cue cue=new Cue{Audio=c,Gain=gain,CancelVersion=cancelVersion,At=System.Diagnostics.Stopwatch.GetTimestamp()};
        System.Threading.Interlocked.Exchange(ref pending,cue);
        return true;
    }
    public void Cancel(){System.Threading.Interlocked.Increment(ref cancelVersion);System.Threading.Interlocked.Exchange(ref pending,null);}
    int cancelVersion;
    void LoadLoop()
    {
        while(running)
        {
            try
            {
                if(bankRequested!=null)LoadBank();
                else {
                Request r=requested;
                if(ready && r!=null && !string.IsNullOrEmpty(r.Path))
                {
                    string current=DefaultOutputId();
                    if(!string.Equals(current,activeOutputId,StringComparison.Ordinal))
                    {ready=false;prepared=null;reopen=true;log("[破甲音频v10.2] 默认输出设备已变化，正在重新预开；期间保留旧播放器兜底。");continue;}
                    FileInfo f=new FileInfo(r.Path);string stamp=f.Exists?f.Length+"|"+f.LastWriteTimeUtc.Ticks:"missing";
                    Clip old=prepared;
                    if(old==null || old.Path!=r.Path || old.Volume!=r.Volume || old.Stamp!=stamp)
                    {
                        if(!f.Exists){prepared=null;}
                        else
                        {
                            float[] samples=Decode(File.ReadAllBytes(r.Path),sampleRate,channels,r.Volume);
                            prepared=new Clip{Path=r.Path,Volume=r.Volume,Stamp=stamp,Samples=samples};
                            log("[破甲音频v10.2] 已预载："+r.Path+"；"+sampleRate+"Hz/"+channels+"声道；触发时不读磁盘。");
                        }
                    }
                }
                }
            }
            catch(Exception ex){prepared=null;bankPrepared=null;log("[破甲音频v10.2] 预载失败，保留原播放器兜底："+ex.Message);}
            changed.WaitOne(1000);
        }
    }
    static string DefaultOutputId()
    {
        AudioInterop.Enumerator e=null;AudioInterop.Device d=null;
        try{e=(AudioInterop.Enumerator)new AudioInterop.MMEnumerator();AudioInterop.Check(e.GetDefaultAudioEndpoint(0,0,out d));string id;AudioInterop.Check(d.GetId(out id));return id;}
        finally{AudioInterop.Release(d);AudioInterop.Release(e);}
    }
    internal static float[] Decode(byte[] data,int targetRate,int targetChannels,int volume)
    {
        if(data.Length<44 || Encoding.ASCII.GetString(data,0,4)!="RIFF" || Encoding.ASCII.GetString(data,8,4)!="WAVE")throw new InvalidDataException("WAV header");
        int format=0,bits=0,ch=0,rate=0,off=-1,len=0,align=0;
        for(int p=12;p+8<=data.Length;)
        {
            int n=BitConverter.ToInt32(data,p+4);if(n<0 || (long)p+8+n>data.Length)throw new InvalidDataException("WAV chunk");
            string id=Encoding.ASCII.GetString(data,p,4);
            if(id=="fmt " && n>=16)
            {format=BitConverter.ToUInt16(data,p+8);ch=BitConverter.ToUInt16(data,p+10);rate=BitConverter.ToInt32(data,p+12);align=BitConverter.ToUInt16(data,p+20);bits=BitConverter.ToUInt16(data,p+22);if(format==65534 && n>=40)format=BitConverter.ToUInt16(data,p+32);}
            if(id=="data"){off=p+8;len=n;}
            long next=(long)p+8+n+(n&1);if(next>int.MaxValue)break;p=(int)next;
        }
        if(off<0 || ch<1 || ch>8 || rate<8000 || rate>384000 || targetRate<8000 || targetChannels<1 || targetChannels>8 || align!=ch*(bits/8) || !((format==1 && (bits==8||bits==16||bits==24||bits==32)) || (format==3 && bits==32)))throw new InvalidDataException("Unsupported PCM WAV");
        int sourceFrames=len/align;if(sourceFrames<1)throw new InvalidDataException("Empty WAV");
        long count=(long)Math.Ceiling((double)sourceFrames*targetRate/rate);if(count*targetChannels>48000*120*8)throw new InvalidDataException("WAV too long");
        float[] result=new float[(int)count*targetChannels];float gain=Math.Max(0,Math.Min(100,volume))/100f;
        for(int f=0;f<count;f++)
        {
            double pos=(double)f*rate/targetRate;int a=Math.Min(sourceFrames-1,(int)pos),b=Math.Min(sourceFrames-1,a+1);float mix=(float)(pos-a);
            for(int c=0;c<targetChannels;c++)
            {
                float v;
                if(targetChannels==1 && ch>1){v=0;for(int s=0;s<ch;s++)v+=(ReadSample(data,off+a*align+s*(bits/8),bits,format)*(1-mix)+ReadSample(data,off+b*align+s*(bits/8),bits,format)*mix)/ch;}
                else {int s=ch==1?0:Math.Min(c,ch-1);v=ReadSample(data,off+a*align+s*(bits/8),bits,format)*(1-mix)+ReadSample(data,off+b*align+s*(bits/8),bits,format)*mix;}
                result[f*targetChannels+c]=float.IsNaN(v)||float.IsInfinity(v)?0:Math.Max(-1,Math.Min(1,v*gain));
            }
        }
        return result;
    }
    static float ReadSample(byte[] b,int p,int bits,int format)
    {
        if(format==3)return BitConverter.ToSingle(b,p);
        if(bits==8)return (b[p]-128)/128f;
        if(bits==16)return (short)(b[p]|b[p+1]<<8)/32768f;
        if(bits==24){int v=b[p]|b[p+1]<<8|b[p+2]<<16;return (v<<8>>8)/8388608f;}
        return BitConverter.ToInt32(b,p)/2147483648f;
    }
    void RenderLoop()
    {
        while(running)
        {
            try{RenderSession();}
            catch(Exception ex){ready=false;prepared=null;Mode="fallback";log("[破甲音频v10.2] 设备不可用，原播放器兜底："+ex.Message);}
            if(running)System.Threading.Thread.Sleep(1000);
        }
    }
    unsafe void RenderSession()
    {
        AudioInterop.Enumerator enumerator=null;AudioInterop.Device device=null;AudioInterop.Client3 client=null;AudioInterop.Render render=null;
        IntPtr format=IntPtr.Zero,mmcss=IntPtr.Zero;var pulse=new System.Threading.AutoResetEvent(false);
        try
        {
            reopen=false;
            enumerator=(AudioInterop.Enumerator)new AudioInterop.MMEnumerator();
            AudioInterop.Check(enumerator.GetDefaultAudioEndpoint(0,0,out device));
            string outputId;AudioInterop.Check(device.GetId(out outputId));activeOutputId=outputId;
            Guid clientId=typeof(AudioInterop.Client3).GUID;object obj;AudioInterop.Check(device.Activate(ref clientId,23,IntPtr.Zero,out obj));client=(AudioInterop.Client3)obj;
            bool raw=false;IntPtr properties=Marshal.AllocHGlobal(16);
            try
            {
                Marshal.WriteInt32(properties,0,16);Marshal.WriteInt32(properties,4,0);Marshal.WriteInt32(properties,8,6);Marshal.WriteInt32(properties,12,1);
                raw=client.SetClientProperties(properties)>=0;
                if(!raw){Marshal.WriteInt32(properties,12,0);client.SetClientProperties(properties);}
            }
            finally{Marshal.FreeHGlobal(properties);}
            AudioInterop.Check(client.GetMixFormat(out format));
            int tag=(ushort)Marshal.ReadInt16(format),ch=(ushort)Marshal.ReadInt16(format,2),rate=Marshal.ReadInt32(format,4),block=(ushort)Marshal.ReadInt16(format,12),bits=(ushort)Marshal.ReadInt16(format,14);
            int sub=tag==65534?(ushort)Marshal.ReadInt16(format,24):tag;
            if(!((sub==3 && bits==32) || (sub==1 && (bits==16 || bits==32))) || block!=ch*bits/8)throw new NotSupportedException("Output mix format "+sub+"/"+bits);
            uint def,fund,min,max;int init=-1;
            if(client.GetSharedModeEnginePeriod(format,out def,out fund,out min,out max)>=0)
            {
                // Minimum engine period is negotiated; do not change the device's exclusive mode or global sample rate.
                init=client.InitializeSharedAudioStream(0x40000,min,format,IntPtr.Zero);PeriodFrames=(int)min;Mode="WASAPI shared/minimum"+(raw?"/RAW":"");
            }
            if(init<0)
            {
                AudioInterop.Release(client);client=null;
                AudioInterop.Check(device.Activate(ref clientId,23,IntPtr.Zero,out obj));client=(AudioInterop.Client3)obj;
                AudioInterop.Check(client.Initialize(0,0x40000,200000,0,format,IntPtr.Zero));
                long period,minimum;AudioInterop.Check(client.GetDevicePeriod(out period,out minimum));PeriodFrames=(int)(rate*period/10000000);Mode="WASAPI shared/default";
            }
            AudioInterop.Check(client.SetEventHandle(pulse.SafeWaitHandle.DangerousGetHandle()));
            uint capacity;AudioInterop.Check(client.GetBufferSize(out capacity));BufferFrames=(int)capacity;Rate=rate;
            Guid renderId=typeof(AudioInterop.Render).GUID;AudioInterop.Check(client.GetService(ref renderId,out obj));render=(AudioInterop.Render)obj;
            IntPtr output;AudioInterop.Check(render.GetBuffer(capacity,out output));AudioInterop.Check(render.ReleaseBuffer(capacity,2));
            sampleRate=rate;channels=ch;ready=true;changed.Set();
            uint task=0;try{mmcss=AudioInterop.AvSetMmThreadCharacteristics("Audio",ref task);}catch{}
            AudioInterop.Check(client.Start());
            long streamLatency;int latencyResult=client.GetStreamLatency(out streamLatency);
            log("[破甲音频v10.2] "+Mode+"；周期="+((double)PeriodFrames*1000/rate).ToString("0.00")+"ms 缓冲="+((double)capacity*1000/rate).ToString("0.00")+"ms 设备报告延迟="+(latencyResult>=0?(streamLatency/10000.0).ToString("0.00"):"未知")+"ms；设备保持打开，共享输出。");
            Clip active=null;float activeGain=1f;int offset=0,seenCancel=cancelVersion;
            while(running && !reopen)
            {
                if(!pulse.WaitOne(200))continue;
                uint padding;AudioInterop.Check(client.GetCurrentPadding(out padding));uint available=capacity-padding;if(available==0)continue;
                Cue cue=System.Threading.Interlocked.Exchange(ref pending,null);
                if(seenCancel!=cancelVersion){active=null;seenCancel=cancelVersion;}
                if(cue!=null && cue.CancelVersion!=cancelVersion)cue=null;
                if(cue!=null){active=cue.Audio;activeGain=cue.Gain;offset=0;System.Threading.Interlocked.Exchange(ref SubmittedRequest,cue.At);}
                AudioInterop.Check(render.GetBuffer(available,out output));
                bool sound=active!=null;
                if(sound)
                {
                    int n=(int)available*ch;byte* dst=(byte*)output;
                    for(int i=0;i<n;i++)
                    {
                        float v=offset<active.Samples.Length?active.Samples[offset++]:0;
                        if(activeGain!=1f)v=Math.Max(-1f,Math.Min(1f,v*activeGain));
                        if(sub==3)((float*)dst)[i]=v;
                        else if(bits==16)((short*)dst)[i]=(short)(v*32767f);
                        else ((int*)dst)[i]=(int)(v*2147483000.0);
                    }
                    if(offset>=active.Samples.Length)active=null;
                }
                AudioInterop.Check(render.ReleaseBuffer(available,sound?0u:2u));
                if(cue!=null)
                {
                    long sent=System.Diagnostics.Stopwatch.GetTimestamp();System.Threading.Interlocked.Exchange(ref SubmittedAt,sent);
                    log("[破甲音频提交v10.2] 请求到送入系统缓冲="+((sent-System.Threading.Interlocked.Read(ref SubmittedRequest))*1000.0/System.Diagnostics.Stopwatch.Frequency).ToString("0.00")+"ms；提交前排队="+((double)padding*1000/rate).ToString("0.00")+"ms（非耳机实测）。");
                }
            }
        }
        finally
        {
            ready=false;prepared=null;System.Threading.Interlocked.Exchange(ref pending,null);
            if(client!=null)try{client.Stop();}catch{}
            if(mmcss!=IntPtr.Zero)try{AudioInterop.AvRevertMmThreadCharacteristics(mmcss);}catch{}
            AudioInterop.Release(render);AudioInterop.Release(client);AudioInterop.Release(device);AudioInterop.Release(enumerator);
            if(format!=IntPtr.Zero)Marshal.FreeCoTaskMem(format);pulse.Dispose();
        }
    }
    public void Dispose(){running=false;Cancel();changed.Set();renderThread.Join(500);loadThread.Join(1500);}
}

static class AudioInterop
{
    public static void Check(int hr){if(hr<0)Marshal.ThrowExceptionForHR(hr);}
    public static void Release(object obj){if(obj!=null && Marshal.IsComObject(obj))Marshal.ReleaseComObject(obj);}
    [DllImport("avrt.dll",CharSet=CharSet.Unicode)]public static extern IntPtr AvSetMmThreadCharacteristics(string task,ref uint index);
    [DllImport("avrt.dll")]public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
    [ComImport,Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]public class MMEnumerator{}
    [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Enumerator
    {
        [PreserveSig]int EnumAudioEndpoints(int flow,uint state,out IntPtr collection);
        [PreserveSig]int GetDefaultAudioEndpoint(int flow,int role,out Device device);
        [PreserveSig]int GetDevice([MarshalAs(UnmanagedType.LPWStr)]string id,out Device device);
        [PreserveSig]int RegisterEndpointNotificationCallback(IntPtr callback);
        [PreserveSig]int UnregisterEndpointNotificationCallback(IntPtr callback);
    }
    [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Device
    {
        [PreserveSig]int Activate(ref Guid iid,uint context,IntPtr parameters,[MarshalAs(UnmanagedType.IUnknown)]out object obj);
        [PreserveSig]int OpenPropertyStore(uint access,out IntPtr properties);
        [PreserveSig]int GetId([MarshalAs(UnmanagedType.LPWStr)]out string id);
        [PreserveSig]int GetState(out uint state);
    }
    [ComImport,Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Client3
    {
        [PreserveSig]int Initialize(int share,uint flags,long duration,long periodicity,IntPtr format,IntPtr session);
        [PreserveSig]int GetBufferSize(out uint frames);
        [PreserveSig]int GetStreamLatency(out long latency);
        [PreserveSig]int GetCurrentPadding(out uint frames);
        [PreserveSig]int IsFormatSupported(int share,IntPtr format,out IntPtr closest);
        [PreserveSig]int GetMixFormat(out IntPtr format);
        [PreserveSig]int GetDevicePeriod(out long normal,out long minimum);
        [PreserveSig]int Start();
        [PreserveSig]int Stop();
        [PreserveSig]int Reset();
        [PreserveSig]int SetEventHandle(IntPtr handle);
        [PreserveSig]int GetService(ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)]out object obj);
        [PreserveSig]int IsOffloadCapable(int category,[MarshalAs(UnmanagedType.Bool)]out bool capable);
        [PreserveSig]int SetClientProperties(IntPtr props);
        [PreserveSig]int GetBufferSizeLimits(IntPtr format,[MarshalAs(UnmanagedType.Bool)]bool eventDriven,out long minimum,out long maximum);
        [PreserveSig]int GetSharedModeEnginePeriod(IntPtr format,out uint normal,out uint fundamental,out uint minimum,out uint maximum);
        [PreserveSig]int GetCurrentSharedModeEnginePeriod(out IntPtr format,out uint period);
        [PreserveSig]int InitializeSharedAudioStream(uint flags,uint period,IntPtr format,IntPtr session);
    }
    [ComImport,Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Render
    {
        [PreserveSig]int GetBuffer(uint frames,out IntPtr data);
        [PreserveSig]int ReleaseBuffer(uint frames,uint flags);
    }
    [ComImport,Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface Capture
    {
        [PreserveSig]int GetBuffer(out IntPtr data,out uint frames,out uint flags,out ulong position,out ulong qpc);
        [PreserveSig]int ReleaseBuffer(uint frames);
        [PreserveSig]int GetNextPacketSize(out uint frames);
    }
}


partial class KillSoundApp
{
    void BattlePreviewArmor(string file,int volume)
    {
        if(!soundEnabled || volume<=0)return;
        if(battleArmorAudio!=null)
        {
            battleArmorAudio.Update(file,volume);
            if(battleArmorAudio.TryPlay(file,volume)){Log("[破甲音频v10.2] 试听使用预开WASAPI通道。");return;}
        }
        PlaySoundFile(file,"试听·破甲音效",volume);
    }
    void BattlePlayArmor()
    {
        if(!soundEnabled || iconVol<=0)return;
        long detected=System.Diagnostics.Stopwatch.GetTimestamp();
        bool fast=battleArmorAudio!=null && battleArmorAudio.TryPlay(iconSound,iconVol);
        if(!fast)PlaySoundFile(iconSound,"破甲音效",iconVol);
        double elapsed=(System.Diagnostics.Stopwatch.GetTimestamp()-detected)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        Log("[破甲路径v10.2] 通道="+(fast?"预开WASAPI":"原播放器兜底")+"；抓屏开始到判定="+((detected-battleFrameAt)*1000.0/System.Diagnostics.Stopwatch.Frequency).ToString("0.00")+"ms；播放请求耗时="+elapsed.ToString("0.00")+"ms。");
    }
}

// v10.4: pure local HUD measurements. All pixel arrays use BGR byte order.
sealed class UltHudModel
{
    public readonly int W,H;
    readonly byte[] full,empty;
    readonly List<int> energy=new List<int>(),edgeA=new List<int>(),edgeB=new List<int>();
    readonly List<double> edgeD=new List<double>();
    public int EnergyPixels {get{return energy.Count;}}
    public int EdgeCount {get{return edgeA.Count;}}
    public UltHudModel(byte[] f,byte[] e,int w,int h)
    {
        W=w;H=h;full=f;empty=e;
        if(f==null || f.Length!=w*h*3)return;
        if(e!=null && e.Length!=f.Length)empty=null;
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
        {
            int p=y*w+x;double nx=(x-(w-1)*.5)/(w*.5),ny=(y-(h-1)*.5)/(h*.5),r=Math.Sqrt(nx*nx+ny*ny);
            // Restrict energy to the ring; the scene and central weapon are excluded.
            if(r>=.57 && r<=1.04 && Warm(f,p))
            {
                if(empty==null || Distance(f,empty,p)>50)energy.Add(p);
            }
            // Interior weapon edges indicate presence independently of ring colour/charge.
            if(x<w*.23 || x>w*.77 || y<h*.25 || y>h*.74 || x%2!=0 || y%2!=0)continue;
            if(x+2<w)AddEdge(p,p+2);
            if(y+2<h)AddEdge(p,p+w*2);
        }
    }
    static double Lum(byte[] p,int i){i*=3;return .114*p[i]+.587*p[i+1]+.299*p[i+2];}
    static bool Warm(byte[] p,int i){i*=3;return .114*p[i]+.587*p[i+1]+.299*p[i+2]>165 && p[i+2]-p[i]>25;}
    static int Distance(byte[] a,byte[] b,int p){p*=3;return Math.Abs(a[p]-b[p])+Math.Abs(a[p+1]-b[p+1])+Math.Abs(a[p+2]-b[p+2]);}
    void AddEdge(int a,int b)
    {
        double d=Lum(full,b)-Lum(full,a);
        if(Math.Abs(d)<42)return;
        if(empty!=null)
        {
            double de=Lum(empty,b)-Lum(empty,a);
            if(de*d<=0 || Math.Abs(de)<24)return;
        }
        edgeA.Add(a);edgeB.Add(b);edgeD.Add(d);
    }
    public bool Observe(byte[] now,out double charge,out double presence)
    {
        charge=-1;presence=0;
        if(full==null || now==null || now.Length!=W*H*3 || edgeA.Count<12 || energy.Count<24)return false;
        int hit=0;
        for(int k=0;k<edgeA.Count;k++)
        {
            double d=Lum(now,edgeB[k])-Lum(now,edgeA[k]);
            if(d*edgeD[k]>0 && Math.Abs(d)>=Math.Max(18,Math.Abs(edgeD[k])*.30))hit++;
        }
        presence=(double)hit/edgeA.Count;
        if(presence<.48)return false;
        double sum=0;
        foreach(int p in energy)
        {
            if(empty==null)sum+=Warm(now,p)?1:0;
            else
            {
                int i=p*3;double dot=0,len=0;
                for(int k=0;k<3;k++){double axis=full[i+k]-empty[i+k];dot+=(now[i+k]-empty[i+k])*axis;len+=axis*axis;}
                sum+=Math.Max(0,Math.Min(1,dot/Math.Max(1,len)));
            }
        }
        charge=sum/energy.Count;return true;
    }
}

sealed class MpMarkerLatch
{
    const int ContinuationMs=280;
    const int MintSightMemoryMs=240;
    int lastSeen,lastAccepted,confirmFrames,mintSightAt;
    bool armed,accepted,hasMintSight;

    public void Reset(int now,bool armed)
    {
        this.armed=armed;
        lastSeen=now;
        confirmFrames=0;
        accepted=hasMintSight=false;
    }

    // The muzzle or kill effect can briefly cover the dot as the red X appears.
    public bool TrackMintSight(bool visible,int now)
    {
        if(visible)
        {
            hasMintSight=true;
            mintSightAt=now;
        }
        return hasMintSight && unchecked((uint)(now-mintSightAt))<=MintSightMemoryMs;
    }

    public bool CheckContinuation(int now)
    {
        return !armed && accepted && unchecked(now-lastAccepted)<=ContinuationMs;
    }

    public bool Observe(bool hit,bool stillVisible,int now,int confirm,int rearmMs,bool supplemental=false)
    {
        if(hit)
        {
            lastSeen=now;
            if(confirmFrames<confirm)confirmFrames++;
            if(!armed || confirmFrames<confirm)return false;
            // The lower contrast ADS fallback can match the fading tail of a
            // recent flash. Keep the main and headshot paths available for a new kill.
            if(supplemental && accepted && unchecked(now-lastAccepted)<ContinuationMs)return false;
            armed=false;
            accepted=true;
            lastAccepted=now;
            return true;
        }
        confirmFrames=0;
        if(stillVisible && CheckContinuation(now))lastSeen=now;
        else if(!armed && unchecked(now-lastSeen)>=rearmMs)armed=true;
        return false;
    }
}


partial class KillSoundApp
{
    readonly ReticlePriority reticlePriority=new ReticlePriority();
    readonly MpHudKillLatch mpHudKillLatch=new MpHudKillLatch();
    internal static readonly RectangleF MpHudFeedRegion=new RectangleF(0,369f/1080f,535f/1920f,60f/1080f);
    internal static readonly RectangleF MpHudScoreRegion=new RectangleF(1084f/1920f,396f/1080f,136f/1920f,72f/1080f);
    bool mpHudShared;
    Rectangle mpHudFeedRect,mpHudScoreRect;

    Rectangle IncludeMpHudCapture(Rectangle original,bool enabledForMarker)
    {
        if(!enabledForMarker)return original;
        Rectangle viewport=CalBounds(0);
        mpHudFeedRect=CalResolve(0,"hudfeed",CalibrationProfile.Map(MpHudFeedRegion,viewport));
        mpHudScoreRect=CalResolve(0,"hudscore",CalibrationProfile.Map(MpHudScoreRegion,viewport));
        Rectangle region=Rectangle.Union(Rectangle.Union(original,mpHudFeedRect),mpHudScoreRect);
        if(!viewport.Contains(region))return original;
        mpHudShared=true;
        return region;
    }

    MpHudKillSample ReadMpHudSample()
    {
        Rectangle feed=mpHudFeedRect,score=mpHudScoreRect;
        feed.Offset(-mergeRect.X,-mergeRect.Y);
        score.Offset(-mergeRect.X,-mergeRect.Y);
        return MpHudKillVision.Scan(mergeBuf,feed,score);
    }
}

// Multiplayer HUD corroboration is independent of the equipped weapon sight.
struct MpHudRowKey
{
    public int BadgeX;
    public ulong Digit, VictimUpper, VictimLower;
    static int Count(ulong value)
    {
        int count=0;
        while(value!=0){value&=value-1;count++;}
        return count;
    }
    public bool Matches(MpHudRowKey other)
    {
        if(BadgeX==0 || other.BadgeX==0 || Math.Abs(other.BadgeX-BadgeX)>2)return false;
        if(other.BadgeX<BadgeX)return other.Matches(this);
        if(other.BadgeX>BadgeX)
        {
            other.Digit=(other.Digit & 0x7f7f7f7f7f7f7f7fUL)<<1;
            other.VictimUpper<<=1;other.VictimLower<<=1;
        }
        int digitUnion=Count(Digit|other.Digit);
        int textUnion=Count(VictimUpper|other.VictimUpper)+Count(VictimLower|other.VictimLower);
        return digitUnion>=5 && textUnion>=8 &&
            Count(Digit&other.Digit)*4>=digitUnion*3 &&
            (Count(VictimUpper&other.VictimUpper)+Count(VictimLower&other.VictimLower))*10>=textUnion*7;
    }
}

struct MpHudKillSample
{
    public bool Own, Skull, Highlighted, Defeated;
    public MpHudRowKey RowKey;
    public int ScoreX,ScoreRadius;
    public ulong Name0, Name1, Name2, Name3;

    static int Bits(ulong value)
    {
        int count=0;
        while(value!=0){value&=value-1;count++;}
        return count;
    }

    public void IntersectName(MpHudKillSample other)
    {
        Name0&=other.Name0;Name1&=other.Name1;
        Name2&=other.Name2;Name3&=other.Name3;
    }
    public void IncludeName(MpHudKillSample other)
    {
        Name0|=other.Name0;Name1|=other.Name1;
        Name2|=other.Name2;Name3|=other.Name3;
    }
    public int NameColumns()
    {
        return Bits(Name0)+Bits(Name1)+Bits(Name2)+Bits(Name3);
    }

    public bool Similar(MpHudKillSample previous)
    {
        int common=Bits(Name0&previous.Name0)+Bits(Name1&previous.Name1)+
                   Bits(Name2&previous.Name2)+Bits(Name3&previous.Name3);
        int union=Bits(Name0|previous.Name0)+Bits(Name1|previous.Name1)+
                  Bits(Name2|previous.Name2)+Bits(Name3|previous.Name3);
        return common*10>=union*7;
    }
}

static class MpHudKillVision
{
    public const int FeedWidth=535, FeedHeight=60;
    public const int ScoreWidth=136, ScoreHeight=72;

    unsafe struct View
    {
        public byte* Pixels;
        public int Stride, W, H, RefW, RefH;
        public byte* At(int x,int y)
        {
            if(W!=RefW)x=(x*W+RefW/2)/RefW;
            if(H!=RefH)y=(y*H+RefH/2)/RefH;
            return Pixels+Math.Max(0,Math.Min(y,H-1))*Stride+Math.Max(0,Math.Min(x,W-1))*3;
        }
    }

    static unsafe View From(BitmapData data,Rectangle relative,int w,int h)
    {
        return new View{Pixels=(byte*)data.Scan0+relative.Y*data.Stride+relative.X*3,
            Stride=data.Stride,W=relative.Width,H=relative.Height,RefW=w,RefH=h};
    }

    static unsafe int Level(byte* p){return (2*p[1]+p[2]+p[0])/4;}
    static unsafe bool Red(byte* p){return p[2]>=132 && p[2]-p[1]>=34 && p[2]-p[0]>=27 && p[1]>=p[0]-22;}
    static unsafe bool Rim(byte* p){return p[2]>=91 && p[2]-p[1]>=25 && p[2]-p[0]>=21;}
    static unsafe bool Warm(byte* p)
    {return p[2]>=165 && p[1]>=145 && p[1]-p[0]>=33 && p[2]-p[0]>=45 && Math.Abs(p[2]-p[1])<=58;}

    static unsafe bool Edge(View view,int x,int y,byte* p,int contrast)
    {return Level(p)-Math.Min(Level(view.At(x,y-2)),Level(view.At(x,y+2)))>=contrast;}

    public static unsafe bool SupportingCross(Bitmap image)
    {
        if(image==null || image.Width<40 || image.Height<40)return false;
        var bounds=new Rectangle(Point.Empty,image.Size);
        var data=image.LockBits(bounds,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            var view=From(data,bounds,120,120);
            int count=0;
            for(int arm=0;arm<4;arm++)
            {
                int dx=(arm&1)==0?-1:1,dy=arm<2?-1:1,hit=0;
                for(int r=18;r<=52;r+=2)
                {
                    int x=60+dx*r,y=60+dy*r;
                    for(int s=-4;s<=4;s++)
                    {
                        byte* p=view.At(x,y+s);
                        if(p[2]<100 || p[2]-p[1]<29 || p[2]-p[0]<18 || p[1]-p[0]>29)continue;
                        int red=p[2]-p[1];
                        byte* a=view.At(x,y+s-4);byte* b=view.At(x,y+s+4);
                        if(red-Math.Max(a[2]-a[1],b[2]-b[1])<15)continue;
                        hit++;
                        break;
                    }
                    if(hit>=3){count++;break;}
                }
                if(count>=2)return true;
                if(count+3-arm<2)return false;
            }
            return false;
        }
        finally{image.UnlockBits(data);}
    }

    public static unsafe MpHudKillSample Scan(Bitmap image,Rectangle feed,Rectangle score)
    {
        var result=new MpHudKillSample();
        if(image==null || feed.Width<220 || feed.Height<28 || score.Width<60 || score.Height<28)return result;
        var bounds=new Rectangle(Point.Empty,image.Size);
        if(!bounds.Contains(feed) || !bounds.Contains(score))return result;
        var data=image.LockBits(bounds,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            ReadFeed(From(data,feed,FeedWidth,FeedHeight),ref result);
            if(!result.Own)result.Defeated=PersonalDeathRow(From(data,feed,FeedWidth,FeedHeight));
            ReadScore(From(data,score,ScoreWidth,ScoreHeight),ref result);
        }
        finally {image.UnlockBits(data);}
        return result;
    }

    // A personal death row reverses the attacker and victim text colours.
    static unsafe bool PersonalDeathRow(View view)
    {
        int redColumns=0,goldColumns=0,redInk=0,goldInk=0;
        for(int x=25;x<490;x++)
        {
            if(x>=195 && x<220)continue;
            int strokes=0;
            for(int y=16;y<=36;y++)
            {
                byte* pixel=view.At(x,y);
                if(x<195 ? Red(pixel) && Edge(view,x,y,pixel,36) :
                    Warm(pixel) && Edge(view,x,y,pixel,62))strokes++;
            }
            if(x<195){redInk+=strokes;if(strokes>=2)redColumns++;}
            else {goldInk+=strokes;if(strokes>=2)goldColumns++;}
            if(x==194 && (redInk<80 || redColumns<31))return false;
        }
        return goldInk>=105 && goldColumns>=31;
    }

    // Locate the count badge from its four light corners around a dark centre.
    // Keep both the digit and the preceding victim glyphs in the identity.
    static unsafe MpHudRowKey ReadRowKey(View view)
    {
        var key=new MpHudRowKey();
        int bestContrast=36,at=0;
        for(int x=210;x<FeedWidth-15;x++)
        {
            // Average the corner ridge to keep a single moving background pixel
            // from shifting the badge to a letter in the victim name.
            int top=Math.Min(BoxLevel(view,x-11,16,1,1),BoxLevel(view,x+11,16,1,1))-
                Math.Max(BoxLevel(view,x-5,16,1,1),BoxLevel(view,x+5,16,1,1));
            if(top<=bestContrast)continue;
            int bottom=Math.Min(BoxLevel(view,x-11,36,1,1),BoxLevel(view,x+11,36,1,1))-
                Math.Max(BoxLevel(view,x-6,36,1,1),BoxLevel(view,x+6,36,1,1));
            int contrast=Math.Min(top,bottom);
            if(contrast<=bestContrast)continue;
            int ink=0;
            for(int y=21;y<=35;y+=2)
                for(int dx=-6;dx<=6;dx+=2)
                {
                    byte* p=view.At(x+dx,y);
                    if(p[2]>120 && p[1]>95 && p[2]-p[0]>30 && p[1]-p[0]>15)ink++;
                }
            if(ink<5)continue;
            if(contrast>bestContrast){at=x;bestContrast=contrast;}
        }
        if(at==0)return key;
        int origin=at/2*2;
        key.BadgeX=origin;
        for(int row=0;row<8;row++)
            for(int col=0;col<8;col++)
            {
                byte* p=view.At(origin-7+2*col,20+2*row);
                if(p[2]>120 && p[1]>95 && p[2]-p[0]>30 && p[1]-p[0]>15)
                    key.Digit|=1UL<<(8*row+col);
            }
        for(int col=0;col<64;col++)
        {
            int x=origin-148+2*col;
            for(int y=16;y<=35;y++)
            {
                byte* p=view.At(x,y);
                if(!Red(p) || !Edge(view,x,y,p,36))continue;
                if(y<26)key.VictimUpper|=1UL<<col;
                else key.VictimLower|=1UL<<col;
            }
        }
        return key;
    }

    static unsafe void ReadFeed(View view,ref MpHudKillSample result)
    {
        int left=0,columns=0,anchor=0;
        for(int x=25;x<195;x++)
        {
            int strokes=0;
            for(int y=15;y<=37;y++)
            {
                byte* p=view.At(x,y);
                if(Warm(p) && Edge(view,x,y,p,62))strokes++;
            }
            left+=strokes;
            if(strokes>=2){columns++;if(x<49)anchor++;}
        }
        if(left<105 || columns<31 || anchor<5)return;

        int right=0;
        for(int x=190;x<490;x++)
        {
            int strokes=0;
            for(int y=16;y<=36;y++)
            {
                byte* p=view.At(x,y);
                if(Red(p) && Edge(view,x,y,p,36))strokes++;
            }
            right+=strokes;
            if(strokes<2 || x<220 || x>=476)continue;
            int bit=x-220;
            ulong mask=1UL<<(bit%64);
            if(bit<64)result.Name0|=mask;
            else if(bit<128)result.Name1|=mask;
            else if(bit<192)result.Name2|=mask;
            else result.Name3|=mask;
        }
        if(right<80)return;
        result.Own=true;
        result.RowKey=ReadRowKey(view);
        // A continuous high-chroma underlay is additional ownership evidence.
        // Plain or foreign rows still require an independently accepted X.
        for(int y=6;y<=14 && !result.Highlighted;y++)
        {
            int lit=0;
            for(int x=26;x<206;x++)
            {
                byte* p=view.At(x,y);
                if(p[1]>=120 && p[0]>=115 && p[1]-p[2]>=20 && p[0]-p[2]>=17)lit++;
            }
            result.Highlighted=lit>=100;
        }
        for(int x=136;x<522;x++)
            for(int y=23;y<=28;y++)
                if(SkullAt(view,x,y)){result.Skull=true;return;}
    }

    static unsafe int BoxLevel(View view,int x,int y,int halfWidth,int halfHeight)
    {
        int sum=0;
        for(int dy=-halfHeight;dy<=halfHeight;dy++)
            for(int dx=-halfWidth;dx<=halfWidth;dx++)sum+=Level(view.At(x+dx,y+dy));
        return sum/((2*halfWidth+1)*(2*halfHeight+1));
    }

    static readonly int[] RingX={-10,10,0,0,-7,7,-7,7},RingY={0,0,-10,10,-7,-7,7,7};

    static unsafe bool SkullAt(View view,int x,int y)
    {
        byte* forehead=view.At(x,y-5);
        if(forehead[1]<135 || forehead[0]<122 || Level(forehead)<151)return false;
        int top=BoxLevel(view,x,y-5,4,1),chin=BoxLevel(view,x,y+5,4,1);
        int eyes=(BoxLevel(view,x-3,y,1,1)+BoxLevel(view,x+3,y,1,1))/2;
        int contrast=Math.Min(top,chin)-eyes;
        if(top<149 || chin<126 || contrast<31)return false;
        int ring=0;
        for(int i=0;i<RingX.Length;i++)
        {
            int px=x+RingX[i],py=y+RingY[i],ink=0;
            for(int dy=-1;dy<=1;dy++)
                for(int dx=-1;dx<=1;dx++)if(Rim(view.At(px+dx,py+dy)))ink++;
            if(ink>=3)ring++;
        }
        if(ring<(contrast>=62?5:7))return false;
        int nearbyName=0;
        for(int dx=-52;dx<=-16;dx+=2)
            for(int dy=-8;dy<=7;dy+=2)
            {
                byte* p=view.At(x+dx,y+dy);
                if(Red(p) && Edge(view,x+dx,y+dy,p,36) && ++nearbyName>=8)return true;
            }
        return false;
    }

    static unsafe bool Yellow(byte* p)
    {return p[2]>=175 && p[1]>=140 && p[2]-p[1]<=75 && p[1]-p[0]>=72 && p[2]-p[0]>=110;}

    static unsafe int YellowCore(View view,int x,int y)
    {
        int count=0;
        for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++)if(Yellow(view.At(x+dx,y+dy)))count++;
        return count;
    }

    static unsafe void ReadScore(View view,ref MpHudKillSample result)
    {
        for(int y=35;y<=43;y++)
            for(int x=26;x<=87;x++)
            {
                if(!Yellow(view.At(x,y)))continue;
                if(YellowCore(view,x,y)<6)continue;
                for(int r=26;r>=Math.Max(8,result.ScoreRadius+2);r-=2)
                {
                    if(YellowCore(view,x-r,y)<6 || YellowCore(view,x+r,y)<6 ||
                       YellowCore(view,x,y-r)<6 || YellowCore(view,x,y+r)<6)continue;
                    int d=r;
                    int corner=Math.Max(Math.Max(YellowCore(view,x-d,y-d),YellowCore(view,x+d,y-d)),
                                        Math.Max(YellowCore(view,x-d,y+d),YellowCore(view,x+d,y+d)));
                    if(corner>=5)continue;
                    result.ScoreX=x;result.ScoreRadius=r;
                    break;
                }
            }
    }


}

sealed class MpHudKillLatch
{
    const int FeedMemoryMs=50000, FeedStabilityMs=34, AssociationMs=192;
    MpHudKillSample pendingRow,committedRow;
    int pendingAt,rowSeen,contextAt,lastPlayed,scoreAt,scoreLast,markerAt,headAt,softAt;
    int wideStart,wideSeen,wideSamples,scoreX,skullSamples;
    bool pending,committed,context,played,scorePending,scoreActive,marker,head,soft;
    public string Source {get;private set;}

    public void Reset()
    {
        pending=committed=context=played=scorePending=scoreActive=marker=head=soft=false;
        associateKey=reuseCountedRow=false;countedKey=candidateKey=new MpHudRowKey();
        textSamples=0;sameVictim=newBadgeEvidence=acceptedSinceKill=scoreRestarted=false;
        consumedText=textEnvelope=new MpHudKillSample();associatedBadge=new MpHudRowKey();
        playedKill=trackedKillRow=EndedLife=false;deathSamples=0;lastObserved=new MpHudKillSample();FreshSkull=false;wideSamples=skullSamples=0;
        evidenceCount=evidenceNext=afterSamples=0;CandidateEvidence=null;
        Source=null;
    }

    // The count badge may be unreadable while the victim text is still stable.
    // Only columns present throughout the association identify a consumed row.
    MpHudKillSample consumedText,textEnvelope;
    int textSamples,textSince,textSeen;
    bool sameVictim,acceptedSinceKill,scoreRestarted;
    void ObserveConsumedText(MpHudKillSample sample,int now)
    {
        sameVictim=false;
        if(!playedKill)return;
        if(unchecked(now-confirmedAt)<=AssociationMs)
        {
            if(!sample.Own)return;
            if(textSamples==0){textEnvelope=consumedText=sample;textSince=now;}
            else
            {
                consumedText.IntersectName(sample);
                textEnvelope.IncludeName(sample);
            }
            textSamples++;textSeen=now;
            return;
        }
        if(textSamples<2 || unchecked(textSeen-textSince)<FeedStabilityMs)return;
        if(unchecked(now-textSeen)>AssociationMs){textSamples=0;return;}
        if(!sample.Own)return;
        MpHudKillSample common=consumedText;
        common.IntersectName(sample);
        int core=consumedText.NameColumns();
        // Both the persistent strokes and the current text must support identity.
        int overlap=common.NameColumns();
        MpHudKillSample supported=sample;
        supported.IntersectName(textEnvelope);
        int columns=sample.NameColumns();
        // Reuse the existing row-key minimum and overlap. Require the common
        // strokes to cover at least one third of the current name as well.
        sameVictim=core>=8 && overlap*10>=core*7 && supported.NameColumns()*10>=columns*7 &&
            overlap*3>=columns;

        if(sameVictim)textSeen=now;
    }

    MpHudRowKey countedKey, candidateKey;
    int candidateSince, lastKeyMatch;
    bool associateKey, reuseCountedRow, newBadgeEvidence;
    MpHudRowKey associatedBadge;

    void ObserveCountedRow(MpHudKillSample sample,int now)
    {
        MpHudRowKey key=sample.RowKey;
        reuseCountedRow=false;newBadgeEvidence=false;
        if(!sample.Own)
        {
            countedKey=new MpHudRowKey();candidateKey=new MpHudRowKey();
            if(unchecked(now-confirmedAt)>AssociationMs)associateKey=false;
            return;
        }
        bool continuous=candidateKey.Matches(key);
        if(!continuous){candidateSince=now;candidateKey=key;}
        bool stable=continuous && unchecked(now-candidateSince)>=FeedStabilityMs;
        if(associateKey && unchecked(now-confirmedAt)>AssociationMs)associateKey=false;
        if(associateKey && stable)
        {
            associatedBadge=countedKey=key;lastKeyMatch=now;associateKey=false;
        }
        // The count may first become readable after the red cross is gone.
        // Bind it only while the independently matched victim text is visible.
        if(associatedBadge.BadgeX==0 && sameVictim && stable)associatedBadge=key;
        newBadgeEvidence=associatedBadge.BadgeX!=0 && key.BadgeX!=0 &&
            (stable && !associatedBadge.Matches(key) ||
             scoreRestarted && Math.Abs(associatedBadge.BadgeX-key.BadgeX)>2);
        if(countedKey.Matches(key))
        {
            lastKeyMatch=now;reuseCountedRow=stable;
        }
        else if(stable || unchecked(now-lastKeyMatch)>AssociationMs)
            countedKey=new MpHudRowKey();
    }

    bool playedKill,trackedKillRow;
    int confirmedAt,matchedAt,deathSamples;
    MpHudKillSample lastObserved,playedRow;
    public bool EndedLife {get;private set;}
    public void NoteConfirmedKill(int now)
    {
        countedKey=new MpHudRowKey();associateKey=true;reuseCountedRow=false;
        textSamples=0;sameVictim=newBadgeEvidence=acceptedSinceKill=scoreRestarted=false;
        consumedText=textEnvelope=new MpHudKillSample();associatedBadge=new MpHudRowKey();
        confirmedAt=now;playedKill=true;deathSamples=0;EndedLife=false;
        trackedKillRow=lastObserved.Own;
        if(trackedKillRow){playedRow=lastObserved;matchedAt=now;}
    }
    void TrackKillRow(MpHudKillSample sample,int now)
    {
        lastObserved=sample;
        if(sample.Defeated)
        {
            if(deathSamples==0)
                trackedKillRow=trackedKillRow && unchecked(now-matchedAt)<=AssociationMs;
            if(deathSamples<2)deathSamples++;
            EndedLife=trackedKillRow && deathSamples>=2;
            return;
        }
        deathSamples=0;EndedLife=false;
        if(sample.Own && playedKill && unchecked(now-confirmedAt)<=AssociationMs)
        {playedRow=sample;trackedKillRow=true;matchedAt=now;}
        else if(trackedKillRow && sample.Own && sample.Similar(playedRow))
            matchedAt=now;
        else if(trackedKillRow && unchecked(now-matchedAt)>AssociationMs)
            trackedKillRow=false;
    }
    struct HudEvidence
    {
        public int Tick, Badge, Score, MarkerFlags;
        public ulong Digit, Name0, Name1, Name2, Name3;
        public override string ToString()
        {
            return Tick+"/"+Badge+"/"+Digit.ToString("X")+"/"+Score+"/"+MarkerFlags+"/"+
                Name0.ToString("X")+"."+Name1.ToString("X")+"."+Name2.ToString("X")+"."+Name3.ToString("X");
        }
    }
    readonly HudEvidence[] evidence=new HudEvidence[8];
    int evidenceNext,evidenceCount,afterSamples;
    public string CandidateEvidence {get;private set;}
    string EvidenceHistory()
    {
        var text=new StringBuilder();
        for(int i=0;i<evidenceCount;i++)
        {
            if(i!=0)text.Append(' ');
            text.Append(evidence[(evidenceNext+evidence.Length-evidenceCount+i)%evidence.Length].ToString());
        }
        return text.ToString();
    }
    void RecordEvidence(MpHudKillSample sample,int now,bool markerAccepted,bool softCross,bool wideShape)
    {
        CandidateEvidence=null;
        var entry=new HudEvidence{Tick=now,Badge=sample.RowKey.BadgeX,Digit=sample.RowKey.Digit,
            Score=sample.ScoreX,MarkerFlags=(sample.Own?1:0)|(markerAccepted?2:0)|(softCross?4:0)|(wideShape?8:0),
            Name0=sample.Name0,Name1=sample.Name1,Name2=sample.Name2,Name3=sample.Name3};
        evidence[evidenceNext]=entry;evidenceNext=(evidenceNext+1)%evidence.Length;
        if(evidenceCount<evidence.Length)evidenceCount++;
        if(afterSamples>0 && --afterSamples==0)CandidateEvidence="候选后采样="+EvidenceHistory();
    }
    public bool FreshSkull {get;private set;}
    public bool ScorePending {get{return scorePending;}}

    public int Observe(MpHudKillSample sample,int now,bool markerAccepted,bool markerHead,bool softCross,bool wideShape)
    {
        RecordEvidence(sample,now,markerAccepted,softCross,wideShape);
        TrackKillRow(sample,now);
        ObserveConsumedText(sample,now);
        ObserveCountedRow(sample,now);
        if(sample.Own && (sample.ScoreX!=0 || scorePending || sample.Highlighted || context && unchecked(now-contextAt)<=FeedMemoryMs))
        {
            rowSeen=now;
            if(!pending || !sample.Similar(pendingRow))
            {pendingRow=sample;pendingAt=now;pending=true;skullSamples=0;}
            if(sample.Skull)skullSamples++;
            else skullSamples=0;
        }
        else if(pending && unchecked(now-rowSeen)>100)
        {pending=false;}
        if(committed && unchecked(now-rowSeen)>900)committed=false;

        bool stable=pending && sample.Own && unchecked(now-pendingAt)>=FeedStabilityMs;
        if(stable && (sample.ScoreX!=0 || scorePending || sample.Highlighted)){contextAt=now;context=true;}

        if(sample.ScoreX!=0)
        {
            // A new score after the previous score has cleared can corroborate
            // a changed row even during the transition into its new badge.
            if(playedKill && unchecked(scoreLast-confirmedAt)>=0 && unchecked(now-scoreLast)>AssociationMs)
                scoreRestarted=true;
            if(!scorePending && (!scoreActive || sample.ScoreX+13<=scoreX))
            {scoreAt=now;scorePending=true;wideSamples=0;}
            scoreActive=true;scoreLast=now;scoreX=sample.ScoreX;
        }
        else if(scoreActive && unchecked(now-scoreLast)>60)scoreActive=false;
        if(scorePending && unchecked(now-scoreAt)>AssociationMs)scorePending=false;

        if(markerAccepted){acceptedSinceKill=true;markerAt=now;marker=true;}
        if(markerHead){headAt=now;head=true;}
        if(softCross){softAt=now;soft=true;}
        if(wideShape && scorePending)
        {
            if(wideSamples==0 || unchecked(now-wideSeen)>58){wideSamples=0;wideStart=now;}
            wideSeen=now;wideSamples++;
        }
        bool recentMarker=marker && unchecked(now-markerAt)<=AssociationMs;
        bool recentHead=head && unchecked(now-headAt)<=AssociationMs;
        bool recentSoft=soft && unchecked(now-softAt)<=155;
        bool recentWide=wideSamples!=0 && unchecked(now-wideSeen)<=115;
        bool cross=recentMarker || recentSoft || recentWide;
        FreshSkull=sample.Own && sample.Skull && skullSamples>=2 && pending && unchecked(now-pendingAt)<=AssociationMs && (!committed || !sample.Similar(committedRow));
        bool recentlyPlayed=played && unchecked(now-lastPlayed)<AssociationMs;
        bool newRow=stable && (!committed || !pendingRow.Similar(committedRow));
        // The new row slides across the preceding one. Give a clear long X
        // time to acquire its skull before committing it as a body kill.
        bool settledType=sample.Skull?skullSamples>=2:(!recentWide || unchecked(now-pendingAt)>=75);
        if(newRow && cross && scorePending && settledType)
        {
            committedRow=pendingRow;
            committed=true;
            if(recentlyPlayed)return 0;
            return Fire(now,sample.Skull,"本人击杀栏");
        }

        // Practice or an unrecognized feed layout keeps the reticle-only path.
        if(!pending && (!context || unchecked(now-contextAt)>FeedMemoryMs))
            return markerAccepted?Fire(now,markerHead,"准星"):0;

        // A streak banner can temporarily replace the personal feed. In that
        // case a new score plus and a sustained long X can confirm a headshot.
        bool wideHead=wideSamples>=3 && unchecked(wideSeen-wideStart)>=60 && unchecked(now-wideSeen)<=68;
        if(EndedLife){scorePending=false;wideSamples=0;}
        if(scorePending && (recentMarker || recentWide) && !recentlyPlayed && unchecked(now-scoreAt)>=100)
        {
            bool isHead=recentHead || wideHead;
            if(sample.Own)isHead=sample.Skull && (skullSamples>=2 || isHead);
            return Fire(now,isHead,"本次得分和准星");
        }
        return 0;
    }

    int Fire(int now,bool isHead,string source)
    {
        marker=scorePending=head=soft=false;
        wideSamples=0;
        Source=source;
        bool independentMarker=unchecked(markerAt-confirmedAt)>AssociationMs &&
            unchecked(now-markerAt)<=AssociationMs && acceptedSinceKill;
        if(source=="本人击杀栏" || source=="本次得分和准星")
        {
            bool duplicateText=sameVictim && !newBadgeEvidence && !independentMarker && (source=="本人击杀栏" || source=="本次得分和准星");
            bool blocked=duplicateText || reuseCountedRow;
            string reason=reuseCountedRow?"已播计数行":duplicateText?"已播目标字形":
                independentMarker?"独立准星候选":newBadgeEvidence?"新行或计数证据":"无已播行匹配";
            CandidateEvidence=source+" "+(blocked?"拒绝":"送交红叉优先判定")+" 原因="+reason+
                " 已播字形列="+consumedText.NameColumns()+" 关联采样="+textSamples+
                " 上次确认="+confirmedAt+" 候选采样="+EvidenceHistory();
            afterSamples=2;
            if(blocked)return 0;
        }
        played=true;lastPlayed=now;
        return isHead?2:1;
    }
}

// Four radial profiles: compact body/head, then tilted body/head. Each row
// samples five transverse positions every two reference pixels. Coefficients
// come from median onset-minus-background crops, pooled across the four arms.
static class ReticleGeometry
{
    static readonly short[][] Profiles = {
        new short[] {
            7,-22,41,-2,-24,-2,24,39,-25,-37,3,6,15,0,-24,31,23,46,-35,
            -66,77,59,68,-98,-105,-75,20,154,22,-122,-69,54,220,-64,-142,-87,39,194,
            -18,-127,-153,80,255,22,-204,-119,77,260,2,-220,-118,114,266,-46,-216,-157,52,
            229,29,-152,-201,100,220,83,-201,-120,82,128,22,-113,-112,41,93,50,-71,-12,
            -7,34,31,-45,17,29,-14,-21,-11,22,19,2,-24,-18,7,7,1,-7,-7
        },
        new short[] {
            56,-4,-3,-12,-37,53,72,65,-75,-116,103,112,95,-124,-186,16,131,99,-88,
            -158,-2,77,123,-57,-142,13,101,85,-67,-132,24,84,96,-78,-126,47,92,102,
            -89,-152,43,103,105,-95,-156,25,142,123,-107,-182,10,162,128,-104,-197,-52,192,
            100,-63,-177,-85,146,125,-26,-160,-34,146,85,-66,-131,-46,111,120,-65,-121,-79,
            164,134,-93,-126,-67,74,159,-52,-114,-16,63,97,-60,-84,33,33,52,-59,-59
        },
        new short[] {
            0,-24,12,0,12,-3,-12,-8,5,19,-15,-19,-5,20,19,3,20,0,-11,
            -11,3,10,-2,-4,-7,-4,5,10,1,-12,29,0,15,-17,-27,33,47,17,
            -47,-50,113,51,49,-109,-104,92,94,39,-104,-121,112,164,34,-142,-168,116,178,
            -6,-120,-168,235,126,-44,-131,-186,198,148,69,-189,-227,194,166,50,-200,-210,188,
            181,-9,-162,-198,130,206,-36,-137,-163,80,148,-4,-106,-118,13,13,7,-15,-17
        },
        new short[] {
            -7,1,-1,-7,14,-9,1,4,2,3,-11,2,1,9,-1,9,-9,3,4,
            -7,46,25,-5,-32,-35,66,64,48,-92,-85,99,120,38,-120,-136,133,149,18,
            -133,-167,115,126,17,-118,-139,123,137,26,-134,-151,127,100,35,-117,-144,130,124,
            24,-123,-155,146,153,33,-151,-181,163,134,27,-160,-165,183,164,-38,-151,-158,163,
            151,-36,-128,-150,164,146,-60,-119,-131,121,108,-35,-95,-99,79,79,-18,-71,-71
        }
    };
    static readonly int[] CoreThreshold=new int[4],CoreCount=new int[4];
    const int Samples=95;
    static readonly int[,] SampleX=new int[8,Samples],SampleY=new int[8,Samples];
    static ReticleGeometry()
    {
        for(int k=0;k<4;k++)
        {
            int peak=0;
            foreach(short v in Profiles[k])peak=Math.Max(peak,(int)v);
            CoreThreshold[k]=(peak+1)/2;
            foreach(short v in Profiles[k])if(v>=CoreThreshold[k])CoreCount[k]++;
        }
        for(int i=0;i<Samples;i++)
        {
            double r=6+2*(i/5),side=-6+3*(i%5);
            int x=(int)Math.Round(44.5+r-side/2), y=(int)Math.Round(44.5+r+side/2);
            for(int arm=0;arm<4;arm++)
            {
                SampleX[arm,i]=Clip(x);SampleY[arm,i]=Clip(y);
                SampleX[arm+4,i]=Clip(89-x);SampleY[arm+4,i]=Clip(y);
                int previous=x;x=89-y;y=previous;
            }
        }
    }
    static int Clip(int n){return Math.Max(0,Math.Min(89,n));}

    // Compare a stroke to its own flanks. A pale hit marker over a red wall
    // brightens green and blue while losing red chroma along the stroke.
    static readonly Point[,,,] ContrastSamples=MakeContrastSamples();
    static Point[,,,] MakeContrastSamples()
    {
        int[] offsets={-6,-5,5,6,-2,-1,0,1,2};
        var points=new Point[7,4,40,offsets.Length];
        for(int tilt=0;tilt<7;tilt++)
        for(int arm=0;arm<4;arm++)
        {
            double angle=(45+90*arm+4*(tilt-3))*Math.PI/180;
            double dx=Math.Cos(angle),dy=Math.Sin(angle);
            for(int i=0;i<40;i++)
            for(int s=0;s<offsets.Length;s++)
            {
                double radius=(3+i)*Math.Sqrt(2);
                int x=Clip((int)Math.Round(44.5+dx*radius-dy*offsets[s]));
                int y=Clip((int)Math.Round(44.5+dy*radius+dx*offsets[s]));
                points[tilt,arm,i,s]=new Point(2*x+1,2*y+1);
            }
        }
        return points;
    }

    static unsafe bool PaleStrokeOnRed(BitmapData data,int width,int height)
    {
        bool paleCross=false;
        for(int tilt=0;tilt<7;tilt++)
        {
            int paleArms=0,redArms=0;
            for(int arm=0;arm<4;arm++)
            {
                int paleRadii=0,redRadii=0;
                for(int i=0;i<16;i++)
                {
                    int flankR=0,flankG=0,flankB=0,flankChroma=0;
                    for(int s=0;s<4;s++)
                    {
                        Point at=ContrastSamples[tilt,arm,7+2*i,s];
                        byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                        flankB+=p[0];flankG+=p[1];flankR+=p[2];
                        flankChroma+=p[2]-Math.Max(p[1],p[0]);
                    }
                    bool pale=false,red=false;
                    for(int s=4;s<9;s++)
                    {
                        Point at=ContrastSamples[tilt,arm,7+2*i,s];
                        byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                        int chroma=4*(p[2]-Math.Max(p[1],p[0]))-flankChroma;
                        const int contrast=4*12; // Four flank samples in the sums above.
                        pale|=chroma<=-contrast && 4*p[1]-flankG>=contrast && 4*p[0]-flankB>=contrast;
                        red|=chroma>=contrast && 4*p[2]-flankR>=contrast;
                    }
                    if(pale)paleRadii++;
                    if(red)redRadii++;
                }
                if(paleRadii>=4)paleArms++;
                if(redRadii>=4)redArms++;
            }
            if(redArms>=3)return false;
            paleCross|=paleArms>=3;
        }
        return paleCross;
    }


    public static unsafe bool HasNeutralMarker(Bitmap image)
    {
        if(image==null || image.Width<40 || image.Height<40)return false;
        int width=image.Width,height=image.Height;
        var data=image.LockBits(new Rectangle(0,0,width,height),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            for(int tilt=0;tilt<7;tilt++)
            {
                int arms=0;
                for(int arm=0;arm<4;arm++)
                {
                    int radii=0;
                    for(int i=0;i<16;i++)
                    {
                        int bgG=0,bgB=0;
                        for(int s=0;s<4;s++)
                        {
                            Point at=ContrastSamples[tilt,arm,7+2*i,s];
                            byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                            bgG+=p[1];bgB+=p[0];
                        }
                        for(int s=4;s<9;s++)
                        {
                            Point at=ContrastSamples[tilt,arm,7+2*i,s];
                            byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                            if(p[1]>=96 && p[0]>=96 && p[2]-Math.Max(p[1],p[0])<32 &&
                                4*p[1]-bgG>=4*64 && 4*p[0]-bgB>=4*64)
                            {radii++;break;}
                        }
                        if(radii>=4)break;
                    }
                    if(radii>=4)arms++;
                }
                if(arms>=3)return true;
            }
            return false;
        }
        finally{image.UnlockBits(data);}
    }


    public static int ResolveType(int confirmed,int profile,bool freshSkull)
    {
        if(confirmed==0 || profile==0 || confirmed==profile)return confirmed;
        return freshSkull?2:1;
    }

    public static int RefineConfirmedType(Bitmap image,int original)
    {
        var rect=new Rectangle(Point.Empty,image.Size);
        var pixels=image.LockBits(rect,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try{return StrokeType(pixels,image.Width,image.Height,original);}
        finally{image.UnlockBits(pixels);}
    }

    static unsafe int StrokeType(BitmapData data,int width,int height,int original)
    {
        // Use the middle two arms at each radius so one muzzle flash or one
        // hidden arm cannot set the length of the cross.
        int* best=stackalloc int[40];
        int* line=stackalloc int[40];
        int* smooth=stackalloc int[40];
        int bestSupport=0;
        for(int tilt=0;tilt<7;tilt++)
        {
            int support=0;
            for(int radius=0;radius<40;radius++)
            {
                int total=0,low=101,high=0;
                for(int arm=0;arm<4;arm++)
                {
                    int bgR=0,bgChroma=0;
                    for(int s=0;s<4;s++)
                    {
                        Point at=ContrastSamples[tilt,arm,radius,s];
                        byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                        bgR+=p[2];bgChroma+=p[2]-Math.Max(p[1],p[0]);
                    }
                    int strength=0;
                    for(int s=4;s<9;s++)
                    {
                        Point at=ContrastSamples[tilt,arm,radius,s];
                        byte* p=(byte*)data.Scan0+(at.Y*height/180)*data.Stride+(at.X*width/180)*3;
                        int chroma=4*(p[2]-Math.Max(p[1],p[0]))-bgChroma;
                        strength=Math.Max(strength,Math.Min(4*p[2]-bgR,chroma)/4);
                    }
                    strength=Math.Min(strength,100);
                    total+=strength;low=Math.Min(low,strength);high=Math.Max(high,strength);
                }
                line[radius]=(total-low-high)/2;
                if(radius>=10 && radius<28)support+=line[radius];
            }
            if(support<=bestSupport)continue;
            bestSupport=support;
            for(int i=0;i<40;i++)best[i]=line[i];
        }
        if(bestSupport==0)return original;
        int peak=0;
        for(int i=0;i<40;i++)
        {
            smooth[i]=(best[i]+(i>0?best[i-1]:0)+(i+1<40?best[i+1]:0))/3;
            if(i>=4 && i<37)peak=Math.Max(peak,smooth[i]);
        }
        if(peak<24)return original;
        int minimum=Math.Max(8,peak/3);
        int run=0,length=0,end=-1;
        for(int i=0;i<40;i++)
        {
            bool inside=smooth[i]>=minimum ||
                (i>0 && i+1<40 && smooth[i-1]>=minimum && smooth[i+1]>=minimum);
            run=inside?run+1:0;
            if(run>length){length=run;end=i;}
        }
        if(length>=30)return 2;
        // A stroke cut off by the capture boundary is only a lower bound.
        int first=end-length+1;
        if(length>=16 && length<=23 && first+3>=15 && end+3<=39)return 1;
        return original;
    }


    public static unsafe int Classify(Bitmap image,out bool colorCross,out int profileType,out double bodyFit,out double headFit)
    {
        profileType=0;bodyFit=headFit=0;
        colorCross=false;
        if(image==null || image.Width<40 || image.Height<40)return 0;
        int w=image.Width,h=image.Height;
        var data=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            double* best=stackalloc double[2];best[0]=best[1]=0;
            Match(data,w,h,0,0,best,ref colorCross);
            if(colorCross && (Math.Max(best[0],best[1])<.75 || Math.Abs(best[0]-best[1])<.07))
            {
                Match(data,w,h,0,2,best,ref colorCross);
                Match(data,w,h,0,-2,best,ref colorCross);
                Match(data,w,h,2,0,best,ref colorCross);
                Match(data,w,h,-2,0,best,ref colorCross);
            }
            if(colorCross && PaleStrokeOnRed(data,w,h))
            {
                colorCross=false;
                return 0;
            }
            bodyFit=best[0];headFit=best[1];
            int winner=best[1]>best[0]?1:0;
            if(best[winner]<.59 || best[winner]-best[1-winner]<.032)return 0;
            profileType=winner+1;
            return StrokeType(data,w,h,profileType);
        }
        finally{image.UnlockBits(data);}
    }
    static unsafe void Match(BitmapData data,int w,int h,int ox,int oy,double* best,ref bool colorCross)
    {
        int* dots=stackalloc int[4];int* band=stackalloc int[5];
        int* inner=stackalloc int[4];int* outer=stackalloc int[4];
        int* core=stackalloc int[16];
        int* pink=stackalloc int[4];
        double* corr=stackalloc double[16];
        for(int mirror=0;mirror<2;mirror++)
        {
            for(int cell=0;cell<16;cell++)core[cell]=0;
            for(int arm=0;arm<4;arm++)
            {
                int index=4*mirror+arm,energy=0;pink[arm]=inner[arm]=outer[arm]=0;
                for(int shape=0;shape<4;shape++)dots[shape]=0;
                for(int i=0;i<Samples;i+=5)
                {
                    int sum=0;bool colored=false;
                    for(int j=0;j<5;j++)
                    {
                        int x=(2*Clip(SampleX[index,i+j]+ox)+1)*w/180,y=(2*Clip(SampleY[index,i+j]+oy)+1)*h/180;
                        byte* p=(byte*)data.Scan0+y*data.Stride+x*3;
                        int red=Math.Min(p[2]-p[1],p[2]-p[0]+5);
                        if(j>0 && j<4 && red>=39 && p[2]>=110 && p[1]-p[0]<=34)colored=true;
                        if(red>=38 && p[2]>=130 && p[1]-p[0]<=26)
                            for(int k=0;k<4;k++)
                                if(Profiles[k][i+j]>=CoreThreshold[k])core[4*k+arm]++;
                        band[j]=Math.Max(0,Math.Min(190,red));sum+=band[j];
                    }
                    if(colored)pink[arm]++;
                    int stripe=Math.Max(0,Math.Max(band[0],Math.Max(band[1],band[2]))-band[4]);
                    if(i>=25 && i<=35)inner[arm]+=stripe;
                    if(i>=50 && i<=70)outer[arm]+=stripe;
                    // Remove the local background separately at every radius.
                    for(int j=0;j<5;j++)
                    {
                        int value=band[j]-(sum+2)/5;
                        energy+=value*value;
                        for(int k=0;k<4;k++)dots[k]+=value*Profiles[k][i+j];
                    }
                }
                double norm=1000*Math.Max(45,Math.Sqrt(energy));
                for(int k=0;k<4;k++)corr[k*4+arm]=dots[k]/norm;
            }
            int coloredArms=0;
            for(int arm=0;arm<4;arm++)if(pink[arm]>=6)coloredArms++;
            if(coloredArms<3)continue;

            for(int k=0;k<4;k++)
            {
                int verified=0;
                for(int arm=0;arm<4;arm++)
                    if(3*core[4*k+arm]>=CoreCount[k])verified++;
                if(verified<3)continue;
                colorCross=true;
                double total=0,weakest=2,second=2;
                for(int j=0;j<4;j++)
                {
                    double c=corr[k*4+j];total+=c;
                    if(c<weakest){second=weakest;weakest=c;}else second=Math.Min(second,c);
                }
                double fit=(total-weakest)/3;
                if(k>=2 && fit>=.64)
                {
                    // Tilted shapes share their outer strokes. Compare the
                    // inner extension to the shaft within each individual arm.
                    int shortArms=0,longArms=0;
                    for(int arm=0;arm<4;arm++)
                    {
                        if(outer[arm]<100)continue;
                        int relative=500*inner[arm]/(3*outer[arm]);
                        if(relative<42)shortArms++;
                        if(relative>58)longArms++;
                    }
                    if(shortArms>=3)fit+=k==2?.08:-.05;
                    if(longArms>=3)fit+=k==3?.08:-.05;
                }
                if(second>=.41)best[k%2]=Math.Max(best[k%2],fit);
            }
        }
    }
}

// Hold a provisional result while the reticle animation resolves. Match each
// fallback to one animation, including a feed row that arrives after playback.
// Collect the same native BGR pixels that the marker detector read. The detector
// owns the ring; only detached sample copies are passed to the writer.
sealed class SightEvidence
{
    public struct Reading
    {
        public Rectangle Region;
        public int Tick, Geometry, Profile, Specialized, A, B, C, D, Center;
        public double BodyFit, HeadFit;
        public bool Mint, RecentMint, MarkerAccepted, WideType, ColorCross, Suppressed;
        public string Detector;
    }
    sealed class Frame
    {
        public Reading Data;
        public int Width, Height, Stride;
        public byte[] Pixels;
        public void Read(Bitmap image, Reading data)
        {
            Data=data;Width=image.Width;Height=image.Height;Stride=(Width*3+3)&~3;
            int size=checked(Stride*Height);
            if(Pixels==null || Pixels.Length!=size)Pixels=new byte[size];
            var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            try
            {
                if(bits.Stride==Stride)Marshal.Copy(bits.Scan0,Pixels,0,size);
                else for(int y=0;y<Height;y++)
                    Marshal.Copy(IntPtr.Add(bits.Scan0,y*bits.Stride),Pixels,y*Stride,Width*3);
            }
            finally{image.UnlockBits(bits);}
        }
        public Frame Copy()
        {
            var f=(Frame)MemberwiseClone();
            f.Pixels=(byte[])Pixels.Clone();
            return f;
        }
        public Bitmap Image()
        {
            Bitmap b=new Bitmap(Width,Height,PixelFormat.Format24bppRgb);
            try
            {
                var bits=b.LockBits(new Rectangle(0,0,Width,Height),ImageLockMode.WriteOnly,PixelFormat.Format24bppRgb);
                try
                {
                    for(int y=0;y<Height;y++)
                        Marshal.Copy(Pixels,y*Stride,IntPtr.Add(bits.Scan0,y*bits.Stride),Width*3);
                }
                finally{b.UnlockBits(bits);}
                return b;
            }
            catch{b.Dispose();throw;}
        }
    }
    sealed class Event
    {
        public readonly List<Frame> Frames=new List<Frame>(6);
        public int Trigger;
        public bool Complete;
        public DateTime Time;
    }
    readonly Frame[] ring={new Frame(),new Frame(),new Frame(),new Frame()};
    readonly string folder;
    readonly Action<string> log;
    readonly object writeLock=new object();
    int next,count,busy;
    Event pending;
    public SightEvidence(string root,Action<string> logger)
    {
        folder=Path.Combine(root,"瞄具红叉取证");log=logger;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try{lock(writeLock){if(Directory.Exists(folder))PurgeOldReports();}}
            catch(Exception ex){log("[瞄具红叉取证] 清理失败 "+ex.Message);}
        });
    }
    void PurgeOldReports()
    {
        var files=Array.FindAll(Directory.GetFiles(folder,"sight-*.html"),
            f=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f),@"^sight-[0-9]{8}-[0-9]{9}-[0-9a-f]{32}\.html$"));
        Array.Sort(files,StringComparer.Ordinal);
        DateTime oldest=DateTime.UtcNow.AddDays(-7);
        for(int i=0;i<files.Length;i++)
            if(i<files.Length-64 || File.GetLastWriteTimeUtc(files[i])<oldest)File.Delete(files[i]);
    }
    public void Reset()
    {
        count=next=0;
        if(pending!=null)
        {
            lock(pending){pending.Complete=true;System.Threading.Monitor.PulseAll(pending);}
            pending=null;
        }
    }
    public void Observe(Bitmap image,Reading data,bool trigger)
    {
        try
        {
            if(image==null){Reset();return;}
            if(count>0)
            {
                var last=ring[(next+ring.Length-1)%ring.Length];
                if(last.Data.Region!=data.Region || last.Width!=image.Width || last.Height!=image.Height ||
                    unchecked((uint)(data.Tick-last.Data.Tick))>240)Reset();
            }
            var current=ring[next];
            current.Read(image,data);
            next=(next+1)%ring.Length;count=Math.Min(count+1,ring.Length);
            if(pending!=null)
            {
                Event previous=pending;
                lock(previous)
                {
                    if(!previous.Complete)previous.Frames.Add(current.Copy());
                    if(trigger || previous.Frames.Count>=previous.Trigger+3)previous.Complete=true;
                    if(previous.Complete){System.Threading.Monitor.PulseAll(previous);pending=null;}
                }
            }
            if(!trigger)return;
            if(System.Threading.Interlocked.Increment(ref busy)>4)
            {
                System.Threading.Interlocked.Decrement(ref busy);
                log("[瞄具红叉取证] 写入积压，本次样本跳过 "+data.Tick);return;
            }
            try
            {
                var packet=new Event{Trigger=count-1,Time=DateTime.Now};
                for(int i=0;i<count;i++)packet.Frames.Add(ring[(next+ring.Length-count+i)%ring.Length].Copy());
                var writer=new System.Threading.Thread(delegate(){Save(packet);});
                writer.Name="瞄具红叉证据写入";
                writer.Start();pending=packet;
            }
            catch{System.Threading.Interlocked.Decrement(ref busy);throw;}
        }
        catch(Exception ex)
        {
            Reset();
            if(trigger)log("[瞄具红叉取证] 采样失败 "+ex.Message);
        }
    }
    void Save(Event packet)
    {
        try
        {
            lock(packet)
            {
                if(!packet.Complete)System.Threading.Monitor.Wait(packet,500);
                packet.Complete=true;
            }
            var text=new StringBuilder("<!doctype html><meta charset=utf-8><title>瞄具红叉现场取证</title><h1>瞄具红叉现场取证</h1>");
            var fire=packet.Frames[packet.Trigger].Data;
            text.AppendFormat("<p>现场时间 {0:yyyy-MM-dd HH:mm:ss.fff}，程序节拍 {1}。触发帧前 {2} 张，后 {3} 张。四臂顺序为左上、右上、左下、右下。旁路试算仅供复核。</p>",
                packet.Time,fire.Tick,packet.Trigger,packet.Frames.Count-packet.Trigger-1);
            for(int i=0;i<packet.Frames.Count;i++)
            {
                Frame frame=packet.Frames[i];var d=frame.Data;
                text.AppendFormat("<h2>{0}（相对触发 {1} ms）</h2>",i==packet.Trigger?"触发帧":i<packet.Trigger?"触发前":"触发后",unchecked(d.Tick-fire.Tick));
                using(var b=frame.Image())
                using(var png=new MemoryStream())
                {
                    int[] support=HeadshotMarkerVision.MeasureSightArms(b);
                    b.Save(png,ImageFormat.Png);
                    text.Append("<img alt='准星原始采样' src='data:image/png;base64,").Append(Convert.ToBase64String(png.ToArray())).Append("'>");
                    text.AppendFormat("<p>旁路四臂双侧对比支持点 {0}，四臂均达标 {1}</p>",string.Join("/",support),Array.TrueForAll(support,n=>n>=6));
                }
                text.AppendFormat("<p>屏幕区域 {0}，采样 {1}×{2}，底层命中 {3}，青点当帧／近期 {4}/{5}，标记接受 {6}，宽臂音种 {7}，红色候选 {8}</p>",
                    d.Region,frame.Width,frame.Height,d.Detector??"无",d.Mint,d.RecentMint,d.MarkerAccepted,d.WideType,d.ColorCross);
                text.AppendFormat("<p>现场臂计数 {0}/{1}/{2}/{3}，中心 {4}，普通／爆头拟合 {5:F3}/{6:F3}，轮廓／几何／瞄具 {7}/{8}/{9}，重复抑制 {10}</p>",
                    d.A,d.B,d.C,d.D,d.Center,d.BodyFit,d.HeadFit,d.Profile,d.Geometry,d.Specialized,d.Suppressed);
            }
            lock(writeLock)
            {
                Directory.CreateDirectory(folder);
                string path=Path.Combine(folder,"sight-"+packet.Time.ToString("yyyyMMdd-HHmmssfff")+"-"+Guid.NewGuid().ToString("N")+".html");
                string temp=path+".tmp";
                try{File.WriteAllText(temp,text.ToString(),Encoding.UTF8);File.Move(temp,path);}
                finally{if(File.Exists(temp))File.Delete(temp);}
                log("[瞄具红叉取证] "+fire.Tick+" "+path);
                PurgeOldReports();
            }
        }
        catch(Exception ex){log("[瞄具红叉取证] 写入失败 "+ex.Message);}
        finally{System.Threading.Interlocked.Decrement(ref busy);}
    }
}



sealed class ReticlePriority
{
    int kind,since,seen,lastFire,fallback,fallbackAt;
    bool fired,latched,started;
    int startAt,lastColor;
    bool sawColor;
    public string Source {get;private set;}
    string fallbackSource;
    int neutralSamples,neutralAt,lastShapeAt,previousSampleAt;
    bool hadShape;
    bool separated;
    public void DiscardScoreCandidate()
    {
        if(fallbackSource=="本次得分和准星")fallback=0;
    }
    public bool CheckNeutral(int now){return fired && !separated && unchecked(now-lastFire)<=400;}
    public void Reset(){kind=fallback=neutralSamples=0;hadShape=separated=false;fired=latched=started=sawColor=false;Source=null;}
    public int Observe(int shape,int now,int other,string source,int specialized,bool visible,bool neutral=false)
    {
        return Decide(shape,now,other,source,specialized,visible,neutral,false);
    }
    public int ObserveBattle(int shape,int now,bool feed,int specialized,bool visible,bool neutral)
    {
        if(!feed)fallback=0;
        return Decide(shape,now,feed?1:0,"本人淘汰栏",specialized,visible,neutral,true);
    }
    int Decide(int shape,int now,int other,string source,int specialized,bool visible,bool neutral,bool confirmedBattleFeed)
    {
        bool sampledContinuously=started && unchecked(now-previousSampleAt)<=64;
        previousSampleAt=now;
        if(!sampledContinuously)hadShape=false;
        if(neutral)
        {
            if(neutralSamples!=0 && unchecked(now-neutralAt)>64)neutralSamples=0;
            neutralAt=now;
            if(++neutralSamples>=2)separated=true;
        }
        else neutralSamples=0;
        if(!started){started=true;startAt=now;}
        if(visible){sawColor=true;lastColor=now;}
        if(!confirmedBattleFeed && (!sawColor || unchecked(now-lastColor)>170))other=0;
        if(latched && unchecked(now-seen)>155)latched=false;
        if(latched && visible && unchecked(now-lastFire)<400)seen=now;
        if(shape!=0 || specialized!=0) 
        {
            if(shape!=0)
            {
                if(latched && hadShape && unchecked(now-lastShapeAt)>155 && unchecked(now-lastFire)>=240)
                    separated=true;
                lastShapeAt=now;hadShape=true;
            }
            if(shape!=kind || unchecked(now-seen)>64){kind=shape;since=now;}
            seen=now;
        }
        if(unchecked(now-startAt)<120){latched=shape!=0;return 0;}
        if(latched || fired && unchecked(now-lastFire)<240)
        {
            fallback=0;
            // Only a separately confirmed red X may cross this guard. A HUD
            // proposal or a momentary loss of the previous X cannot reopen it.
            if(separated && shape!=0 && unchecked(now-since)>=12)
                return Finish(shape,now,"红叉形状");
            if(!separated)kind=0;
            return 0;
        }
        if(specialized!=0)return Finish(specialized,now,"准星红叉");
        if(other!=0 && fallback==0){fallback=other;fallbackAt=now;fallbackSource=source;}
        if(shape!=0 && unchecked(now-since)>=12)return Finish(shape,now,"红叉形状");
        if(confirmedBattleFeed && shape!=0)return 0;
        if(fallback!=0 && unchecked(now-fallbackAt)>=90)return Finish(fallback,now,fallbackSource);
        return 0;
    }
    int Finish(int choice,int now,string source)
    {if(unchecked(now-lastShapeAt)>155)hadShape=false;neutralSamples=0;separated=false;Source=source;lastFire=now;seen=now;fired=latched=true;fallback=kind=0;return choice;}
}

static class HeadshotMarkerVision
{
    // Distances are in the existing 120 x 120 normalized center capture.
    // A lethal headshot has four colored strokes continuing toward the reticle.
    // The ordinary X leaves the inner sampling band empty.
    static unsafe int Bias(byte* p)
    {
        return Math.Min(p[2] - p[1], p[2] - p[0] + 9);
    }

    static unsafe byte* Pixel(byte* pixels, int stride, int width, int height, int x, int y)
    {
        if (width != 120) x = (x * width + 60) / 120;
        if ((uint)y >= 120) y = Math.Max(0,Math.Min(119,y));
        if (height != 120) y = Math.Min(height-1,(y * height + 60) / 120);
        return pixels + y * stride + x * 3;
    }

    // Score a scan across one diagonal stroke against the local color on its
    // two sides. Two colored pixels avoid single-pixel codec and muzzle noise.
    static unsafe int Stroke(byte* pixels, int stride, int width, int height, int x, int y, bool bothSides=false, int halfWidth=4)
    {
        int best = -90, second = -90;
        for (int offset = -halfWidth; offset <= halfWidth; offset++)
        {
            byte* p = Pixel(pixels, stride, width, height, x, y + offset);
            if (p[2] < 95 || p[2] - p[1] < 32 || p[2] - p[0] < 21) continue;
            if (bothSides && (p[1]-p[0]>48 || 2*(p[1]-p[0])>p[2]-p[1]+55)) continue;
            int bias = Bias(p);
            if (bias >= best) { second = best; best = bias; }
            else if (bias > second) second = bias;
        }
        if (second < 34) return 0;

        int left = 0, right = 0;
        for (int offset = 6; offset <= 10; offset += 2)
        {
            left += Bias(Pixel(pixels, stride, width, height, x, y - offset));
            right += Bias(Pixel(pixels, stride, width, height, x, y + offset));
        }
        return 3 * second - (bothSides ? Math.Max(left, right) : Math.Min(left, right));
    }

    public static bool Marker(Bitmap image)
    {
        bool mintSight;
        return Scan(image,out mintSight);
    }

    public static unsafe bool Scan(Bitmap image,out bool mintSight)
    {
        mintSight=false;
        if (image == null || image.Width < 40 || image.Height < 40) return false;
        int width = image.Width, height = image.Height;
        var data = image.LockBits(new Rectangle(0, 0, width, height),
                                  ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte* pixels = (byte*)data.Scan0;
            mintSight=HasMintSight(pixels,data.Stride,width,height);
            int strongInner = 0;
            for (int arm = 0; arm < 4; arm++)
            {
                int dx = (arm & 1) == 0 ? -1 : 1;
                int dy = arm < 2 ? -1 : 1;
                int supported = 0;
                for (int radius = 10; radius <= 17; radius++)
                {
                    int contrast = Stroke(pixels, data.Stride, width, height,
                                          60 + dx * radius, 60 + dy * radius);
                    if (contrast >= 3 * 16) supported++;
                    if (contrast >= 3 * 28) strongInner++;
                }
                if (supported < 5) return false;
            }
            if (strongInner < 20) return false;
            // Permit one partially obscured outer arm when the four inner
            // strokes are exceptionally clear.
            int required = strongInner >= 26 ? 3 : 4, outerArms = 0, longArms = 0;
            for (int arm = 0; arm < 4; arm++)
            {
                int dx = (arm & 1) == 0 ? -1 : 1;
                int dy = arm < 2 ? -1 : 1;
                int supported = 0;
                for (int radius = 19; radius <= 38; radius++)
                {
                    if (Stroke(pixels, data.Stride, width, height,
                               60 + dx * radius, 60 + dy * radius) >= 3 * 16) supported++;
                    if (supported >= 10) break;
                }
                if (supported >= 5) outerArms++;
                if (supported >= 10) longArms++;
                // A broad red light over the reticle can cover the inner samples.
                // Two longer outer strokes make the red X distinguishable there.
                if (outerArms >= required && longArms >= 2) return HasOutlinedOuterArms(pixels,data.Stride,width,height);
                if (outerArms + 3 - arm < required || longArms + 3 - arm < 2) return false;
            }
            return false;
        }
        finally { image.UnlockBits(data); }
    }

    // A red surface with white lettering can look redder than one flank.
    // Require an actual narrow red line against both sides on three arms.
    static unsafe bool HasOutlinedOuterArms(byte* pixels,int stride,int width,int height)
    {
        int confirmed=0;
        for(int arm=0;arm<4;arm++)
        {
            int dx=(arm&1)==0?-1:1,dy=arm<2?-1:1;
            int supported=0;
            for(int radius=12;radius<=38;radius++)
                if(Stroke(pixels,stride,width,height,60+dx*radius,60+dy*radius,true)>=50 && ++supported>=6)
                {
                    if(++confirmed>=3)return true;
                    break;
                }
            if(confirmed+3-arm<3)return false;
        }
        return false;
    }

    // Offline evidence only. Apply the existing two-flank outline measurement
    // independently to all four arms, using the shared reticle center.
    public static unsafe int[] MeasureSightArms(Bitmap image)
    {
        int[] support=new int[4];
        var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            for(int arm=0;arm<4;arm++)
            {
                int dx=(arm&1)==0?-1:1,dy=arm<2?-1:1;
                for(int radius=12;radius<=38;radius++)
                    if(Stroke((byte*)bits.Scan0,bits.Stride,image.Width,image.Height,
                        60+dx*radius,60+dy*radius,true)>=50)support[arm]++;
            }
        }
        finally{image.UnlockBits(bits);}
        return support;
    }
    static unsafe bool HasMintSight(byte* pixels,int stride,int width,int height)
    {
        int dot=0;
        for(int y=56;y<=64;y++)
            for(int x=56;x<=64;x++)
            {
                byte* p=Pixel(pixels,stride,width,height,x,y);
                if(IsMintPixel(p) && ++dot>=7)return true;
            }
        return false;
    }

    static unsafe bool IsMintPixel(byte* pixel)
    {
        int b=pixel[0],g=pixel[1],r=pixel[2];
        return g>=178 && g-r>=34 && g-b<=65 && b-r>=16;
    }

    static unsafe bool HasDisplacedMintSight(byte* pixels,int stride,int width,int height)
    {
        // The localized dot follows recoil, while the X stays at screen center.
        for(int y=38;y<=82;y+=2)
            for(int x=50;x<=70;x+=2)
            {
                if(!IsMintPixel(Pixel(pixels,stride,width,height,x,y)))continue;
                int core=0;
                for(int dy=-1;dy<=1;dy++)
                    for(int dx=-1;dx<=1;dx++)
                        if(IsMintPixel(Pixel(pixels,stride,width,height,x+dx,y+dy)))core++;
                if(core<7)continue;
                if(!IsMintPixel(Pixel(pixels,stride,width,height,x,y-6)) &&
                   !IsMintPixel(Pixel(pixels,stride,width,height,x,y+6)))return true;
            }
        return false;
    }

    // A wide X can miss the ordinary detector's fixed center bands. Confirm
    // narrow red strokes on both flanks before it may independently fire.
    public static unsafe bool OutlinedWideMarker(Bitmap image,bool recentMintSight)
    {
        if (image == null || image.Width < 40 || image.Height < 40) return false;
        int width=image.Width,height=image.Height;
        var data=image.LockBits(new Rectangle(0,0,width,height),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            byte* pixels=(byte*)data.Scan0;
            if(!recentMintSight && !HasDisplacedMintSight(pixels,data.Stride,width,height))return false;
            int compactArms=0;
            for(int arm=0;arm<4;arm++)
            {
                int dx=(arm&1)==0?-1:1,dy=arm<2?-1:1;
                if(OutlinedWideBand(pixels,data.Stride,width,height,60,60,dx,dy,14,23,5) && ++compactArms>=3)return false;
            }
            if(OutlinedWideAt(pixels,data.Stride,width,height,60,60))return true;
            for(int y=57;y<=63;y+=3)
                for(int x=57;x<=63;x+=3)
                    if((x!=60 || y!=60) && OutlinedWideAt(pixels,data.Stride,width,height,x,y))return true;
            return false;
        }
        finally { image.UnlockBits(data); }
    }

    static unsafe bool OutlinedWideAt(byte* pixels,int stride,int width,int height,int cx,int cy)
    {
        int middle=0,outer=0,filledInner=0;
        for(int arm=0;arm<4;arm++)
        {
            int dx=(arm&1)==0?-1:1,dy=arm<2?-1:1;
            if(OutlinedWideBand(pixels,stride,width,height,cx,cy,dx,dy,16,24,6) && ++filledInner>=2)return false;
            if(OutlinedWideBand(pixels,stride,width,height,cx,cy,dx,dy,22,27,5) &&
               OutlinedWideBand(pixels,stride,width,height,cx,cy,dx,dy,19,34,9))
            {
                middle++;
                if(OutlinedWideBand(pixels,stride,width,height,cx,cy,dx,dy,40,52,4))outer++;
            }
            int remaining=3-arm;
            if(middle+remaining<3 || outer+remaining<2)return false;
        }
        return middle>=3 && outer>=2;
    }

    static unsafe bool OutlinedWideBand(byte* pixels,int stride,int width,int height,
        int cx,int cy,int dx,int dy,int start,int end,int needed)
    {
        int supported=0;
        for(int radius=start;radius<=end;radius++)
        {
            int x=cx+dx*radius,y=cy+dy*radius;
            for(int offset=-2;offset<=2;offset++)
            {
                if(Stroke(pixels,stride,width,height,x,y+offset,true,3)<46)continue;
                if(++supported>=needed)return true;
                break;
            }
            if(supported+end-radius<needed)return false;
        }
        return false;
    }

    // Called only after a regular red X is already confirmed.
    // The sight is evidence for the wider rendering, never evidence of a kill.
    public static bool WideMarker(Bitmap image)
    {
        return WideMarkerAfterKill(image,false);
    }

    public static unsafe bool WideMarkerAfterKill(Bitmap image,bool recentMintSight)
    {
        if (image == null || image.Width < 40 || image.Height < 40) return false;
        int width = image.Width, height = image.Height;
        var data = image.LockBits(new Rectangle(0, 0, width, height),
                                  ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte* pixels = (byte*)data.Scan0;
            if(!recentMintSight && !HasDisplacedMintSight(pixels,data.Stride,width,height))return false;

            int middleArms = 0, outerArms = 0;
            for (int arm = 0; arm < 4; arm++)
            {
                int dx = (arm & 1) == 0 ? -1 : 1;
                int dy = arm < 2 ? -1 : 1;
                if (WideBand(pixels, data.Stride, width, height, dx, dy, 19, 34, 11))
                    middleArms++;
                if (WideBand(pixels, data.Stride, width, height, dx, dy, 43, 52, 8))
                    outerArms++;
                if (middleArms >= 3 && outerArms >= 2) return true;
                int remaining = 3 - arm;
                if (middleArms + remaining < 3 || outerArms + remaining < 2) return false;
            }
            return false;
        }
        finally { image.UnlockBits(data); }
    }

    static unsafe bool WideBand(byte* pixels, int stride, int width, int height,
                                int dx, int dy, int start, int end, int needed)
    {
        int supported = 0;
        for (int radius = start; radius <= end; radius++)
        {
            int x = 60 + dx * radius, y = 60 + dy * radius;
            for (int offset = -2; offset <= 2; offset++)
            {
                if (Stroke(pixels, stride, width, height, x, y + offset) < 48) continue;
                if (++supported >= needed) return true;
                break;
            }
            if (supported + end - radius < needed) return false;
        }
        return false;
    }
}

static class MultiplayerVision
{
    public static bool Marker(Bitmap image,int minimum,int maxCenter,int[] arms,out int center)
    {
        bool stillVisible;
        return MarkerWithContinuation(image,minimum,maxCenter,arms,out center,false,out stillVisible);
    }

    public static bool MarkerWithContinuation(Bitmap image,int minimum,int maxCenter,int[] arms,
        out int center,bool checkContinuation,out bool stillVisible)
    {
        string detector;
        return MarkerWithEvidence(image,minimum,maxCenter,arms,out center,checkContinuation,out stillVisible,out detector);
    }
    public static bool MarkerWithEvidence(Bitmap image,int minimum,int maxCenter,int[] arms,
        out int center,bool checkContinuation,out bool stillVisible,out string detector)
    {
        detector=null;
        stillVisible=false;
        int continuationCenter=checkContinuation?maxCenter+20:maxCenter;
        bool fourArms=MarkerLegacy(image,minimum,continuationCenter,arms,out center);
        if(fourArms)
        {
            double area=image.Width*image.Height/14400.0;
            if(!checkContinuation || center<=Math.Max(8,maxCenter*area)){detector="四臂几何";return true;}
            // The arms still fit the established cross. Center noise may keep
            // an accepted flash visible; this evidence cannot start a new one.
            stillVisible=true;
        }
        if(image==null || image.Width<40 || image.Height<40)return false;
        bool scoped=ScopeMarkerVision.Marker(image,minimum,maxCenter,arms,center);
        if(scoped)detector="瞄镜红叉";
        return scoped;
    }

    public static unsafe bool MarkerLegacy(Bitmap image,int minimum,int maxCenter,int[] arms,out int center)
    {
        center=0;Array.Clear(arms,0,4);if(image==null || image.Width<40 || image.Height<40)return false;
        int[] diagonal=new int[4];double[] sx=new double[4],sy=new double[4],sxx=new double[4],syy=new double[4],sxy=new double[4];
        int outside=0;BitmapData data=null;
        try
        {
            data=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
            {
                byte* q=(byte*)data.Scan0+(long)y*data.Stride+x*3;
                if(q[2]<150 || q[2]-q[1]<55 || q[2]-q[0]<55)continue;
                double dx=(x-image.Width/2)*120.0/image.Width,dy=(y-image.Height/2)*120.0/image.Height,ax=Math.Abs(dx),ay=Math.Abs(dy);
                if(ax<=14 && ay<=14){center++;continue;}
                if(ax>=19 && ax<=47 && ay>=19 && ay<=49)
                {
                    int k=(dy<0?0:2)+(dx>0?1:0);arms[k]++;
                    if(Math.Abs(ax-ay)<=9)diagonal[k]++;
                    sx[k]+=ax;sy[k]+=ay;sxx[k]+=ax*ax;syy[k]+=ay*ay;sxy[k]+=ax*ay;
                }
                else if(ax>=19 && ax<=49 && ay<=49 || ay>=19 && ay<=49 && ax<=49)outside++;
            }
        }
        finally {if(data!=null)image.UnlockBits(data);}
        int min=int.MaxValue,max=0,total=0;
        double scale=image.Width*image.Height/14400.0;
        for(int k=0;k<4;k++)
        {
            int n=arms[k];min=Math.Min(min,n);max=Math.Max(max,n);total+=n;
            if(n<Math.Max(12,minimum*scale) || diagonal[k]<n*.60)return false;
            double vx=sxx[k]-sx[k]*sx[k]/n,vy=syy[k]-sy[k]*sy[k]/n,cov=sxy[k]-sx[k]*sy[k]/n;
            if(vx<=0 || vy<=0 || cov/Math.Sqrt(vx*vy)<.45)return false;
        }
        return center<=Math.Max(8,maxCenter*scale) && max<=min*4 && outside<=total*.4;
    }
}

partial class KillSoundApp
{
    readonly object ultStateLock=new object(),mpStateLock=new object(),pairStateLock=new object(),mpBindingLock=new object();
    UltHudModel ultHud;
    int ultHudCaptureAt,ultEmptySince;
    byte[] ultLatestPx;
    double ultPresence;
    int ultAudioGeneration,mpGeneration,bgmGeneration;
    int ultAudioSkill;
    volatile bool mpNeedsBaseline=true;
    bool mpForegroundOnly=true;
    Rectangle mpBounds=Rectangle.Empty;
    IntPtr mpWindow=IntPtr.Zero;
    int mpBindAt;
    bool mpWasActive;
    int[] deathNegX=new int[0],deathNegY=new int[0];
    bool cfgLoading;
    string[] cfgInputLines;
    string cfgPendingStamp="";
    readonly object cfgIoLock=new object();
    System.Threading.Timer ultDeadline;
    string warmSoundSignature="",templateSignature="";

    void MaybeWarmSounds()
    {
        WarmMpMedalSound();
        string signature=MpProgressSignature()+mpHeadshotSound+"\n"+mpHeadshotVolume+"\n"+mpKillSound+"\n"+mpKillVol+"\n"+brKillSound+"\n"+brKillVol+"\n"+brHeadshotSound+"\n"+brHeadshotVolume+"\n"+knockSound+"\n"+knockVol+"\n"+iconSound+"\n"+iconVol;
        if(signature==warmSoundSignature)return;warmSoundSignature=signature;WarmMpKillSounds();WarmKnockSound();WarmBattleKillSound();BattleWarmSounds();
    }



    string CurrentTemplateSignature()
    {
        StringBuilder result=new StringBuilder();
        foreach(string path in new[]{UltRefPath(ultSkillIndex,true),UltRefPath(ultSkillIndex,false),deathReplayTemplateFile})
        {
            if(string.IsNullOrEmpty(path))continue;
            string file=Path.IsPathRooted(path)?path:Path.Combine(Application.StartupPath,path);
            result.Append(file);if(File.Exists(file)){FileInfo info=new FileInfo(file);result.Append(info.LastWriteTimeUtc.Ticks).Append('/').Append(info.Length);}result.Append('|');
        }
        return result.ToString();
    }
    void CheckTemplateChanges()
    {
        string signature=CurrentTemplateSignature();
        if(string.IsNullOrEmpty(templateSignature)){templateSignature=signature;return;}
        if(signature==templateSignature)return;
        StopModeAudio("模板文件已更新");ReloadUltRefs();LoadDeathReplayTemplate();ResetDetectionState();
        templateSignature=signature;
        Log("[v10.4] 已刷新修改过的模板");
    }

    bool MultiplayerAllowed()
    {
        if(calibrationEditing || !enabled || gameMode!=0)return false;
        lock(mpBindingLock)return MultiplayerAllowedCore();
    }
    bool MultiplayerAllowedCore()
    {
        if(!enabled || gameMode!=0)return false;
        IntPtr active=GetForegroundWindow();
        if(!mpForegroundOnly){mpBounds=mpViewport.Observe(IntPtr.Zero,Screen.PrimaryScreen.Bounds);return true;}
        if(active==IntPtr.Zero || IsIconic(active))return false;
        int now=Environment.TickCount;
        if(active==mpWindow && unchecked(now-mpBindAt)<80 && !mpBounds.IsEmpty)return true;
        StringBuilder cls=new StringBuilder(128);GetClassName(active,cls,128);
        if(cls.ToString().IndexOf("UnityWndClass",StringComparison.OrdinalIgnoreCase)<0){mpBounds=Rectangle.Empty;return false;}
        RECT r;POINT p=new POINT();
        if(!GetClientRect(active,out r) || !ClientToScreen(active,ref p))return false;
        Rectangle bounds=new Rectangle(p.X,p.Y,r.Right-r.Left,r.Bottom-r.Top);
        if(bounds.Width<640 || bounds.Height<480 || !SystemInformation.VirtualScreen.Contains(bounds))return false;
        bounds=mpViewport.Observe(active,bounds);
        if(active!=mpWindow || bounds!=mpBounds){System.Threading.Interlocked.Increment(ref mpGeneration);mpNeedsBaseline=true;}
        mpBindAt=now;mpWindow=active;mpBounds=bounds;return true;
    }
    Rectangle MpRect(int x,int y,int w,int h)
    {
        Rectangle b=mpBounds.IsEmpty?Screen.PrimaryScreen.Bounds:mpBounds;
        double sx=(double)b.Width/battleReferenceW,sy=(double)b.Height/battleReferenceH;
        return new Rectangle(b.X+(int)Math.Round(x*sx),b.Y+(int)Math.Round(y*sy),Math.Max(1,(int)Math.Round(w*sx)),Math.Max(1,(int)Math.Round(h*sy)));
    }
    Bitmap CaptureReference(Rectangle r,int w,int h,ref Bitmap buffer,ref Graphics graphics)
    {
        Bitmap captured=GetBuf(ref buffer,ref graphics,r.X,r.Y,r.Width,r.Height);
        if(captured.Width==w && captured.Height==h)return (Bitmap)captured.Clone();
        Bitmap normalized=new Bitmap(w,h,PixelFormat.Format24bppRgb);
        using(Graphics g=Graphics.FromImage(normalized))g.DrawImage(captured,new Rectangle(0,0,w,h));
        return normalized;
    }

    void ResetMpRuntime()
    {
        lock(mpStateLock)
        {
            if(sightEvidence!=null)sightEvidence.Reset();
            mpCandidateFirst=0;mpCandidateSeenAt=0;aimLiveHudAt=0;
            mpMedalLatch.Reset();
            System.Threading.Interlocked.Increment(ref mpGeneration);
            mpMarkerLatch.Reset(Environment.TickCount,false);markShown=false;
            lastKillAtMs=lastMarkFireAt=lastFeedFireAt=lastTrigger=0;
            lastFeedSeq=mergeSeq;mpNeedsBaseline=true;
            deathPresent=false;deathHitStreak=0;lastDeathScan=0;
            lock(pairStateLock){feedWait.Clear();markWait.Clear();}
        }
    }


    void EndUltRun(string why,bool stopVoice)
    {
        lock(ultStateLock)
        {
            ResetUltTriggerState();
            ultRunning=false;ultArmed=false;ultEndFrames=ultEmptyFrames=ultEmptySince=ultFullFrames=ultDropFrames=0;
            ultKeyHitRaw=ultKeyHitHook=ultKeyLatched=false;ultAudioCheckAt=0;ultWasFull=false;
            StopUltAudioAll(why,stopVoice);
        }
    }

    void StopModeAudio(string why)
    {
        ResetMpProgressCount(why, false);
        CancelEventAudio();
        System.Threading.Interlocked.Increment(ref bgmGeneration);
        EndUltRun(why,true);
        if(bgmPlaying || bgmManualPaused)StopBgm(why);
        myKillCount=0;bgmManualPaused=false;
    }




    bool UltAudioCurrent(int generation)
    {
        return generation==System.Threading.Interlocked.CompareExchange(ref ultAudioGeneration,0,0)
            && enabled && gameMode==0 && ultEnabled && !ultSuspended && ultRunning
            && ultAudioSkill==ultSkillIndex && ultUse[ultSkillIndex]==1;
    }
    void CancelUltDeadline()
    {
        var t=System.Threading.Interlocked.Exchange(ref ultDeadline,null);if(t!=null)t.Dispose();
    }
    void ArmUltDeadline(int generation)
    {
        CancelUltDeadline();
        if(ultMaxRunMs<=0)return;
        ultDeadline=new System.Threading.Timer(delegate(object unused)
        {
            lock(ultStateLock)
            {
                if(!UltAudioCurrent(generation))return;
                EndUltRun("到达技能最长时限",true);Log("[v10.4] 终极技能到期停止（独立计时）");
            }
        },null,ultMaxRunMs,System.Threading.Timeout.Infinite);
    }
    void DelayOnUi(int milliseconds,Action action)
    {
        OnUi(delegate
        {
            Timer timer=new Timer();timer.Interval=milliseconds;
            timer.Tick+=delegate {timer.Stop();timer.Dispose();try{action();}catch(Exception ex){Log("[v10.4] 延迟任务失败："+ex.Message);}};
            timer.Start();
        });
    }

    void RebuildUltHud()
    {
        ResetUltTriggerState();
        ultHud=new UltHudModel(ultFullPx,ultEmptyPx,ultW,ultH);
        ultCharge=-1;ultArmed=false;ultFullFrames=ultEndFrames=ultEmptyFrames=0;
        ultHudCaptureAt=0;
    }

    void UltTickFixed(int now,bool urgent)
    {
        lock(ultStateLock)
        {
            if(!enabled || !ultEnabled || gameMode!=0 || ultSuspended || ultUse[ultSkillIndex]!=1)
            {
                ResetUltTriggerState();ultKeyHitRaw=ultKeyHitHook=ultKeyLatched=false;
                if(ultRunning)EndUltRun("技能已禁用或检测已停止",true);
                return;
            }
            if(ultRunning && ultMaxRunMs>0 && unchecked(now-ultRunStart)>=ultMaxRunMs)
            {EndUltRun("到达技能最长时限",true);return;}
            if(!MultiplayerAllowed())
            {ResetUltTriggerState();ultKeyHitRaw=ultKeyHitHook=ultKeyLatched=false;ultEndFrames=ultEmptyFrames=ultFullFrames=0;ultArmed=false;ultCharge=-1;ultKeyWasFocused=false;return;}
            if(ultReadyContext!=mpGeneration){ResetUltTriggerState(true);ultReadyContext=mpGeneration;}
            if(!ultKeyWasFocused){ultKeyWasFocused=true;ultInput.Synchronize((GetAsyncKeyState(ultKeyVk)&0x8000)!=0);}
            if(!urgent && unchecked(now-ultLastTick)<Math.Max(25,ultSampleMs))return;
            if(!urgent)ultLastTick=now;
            // X may reuse only a recent verified HUD frame. End evidence always uses new captures.
            if(!urgent || ultBuf==null || unchecked(now-ultHudCaptureAt)>160)
            {
                using(Bitmap b=CaptureReference(CalUltRect(),ultW,ultH,ref ultCaptureBuf,ref ultCaptureG))
                {if(ultBuf!=null)ultBuf.Dispose();ultBuf=(Bitmap)b.Clone();}
                ultHudCaptureAt=Environment.TickCount;
            }
            byte[] px=ReadRgb(ultBuf);ultLatestPx=px;
            bool key=ConsumeUltKey();ProcessUltFrame(Environment.TickCount,urgent,px,key);
        }
    }


    void ProcessUltFrameLegacyRemoved() {}

    Bitmap ultCaptureBuf;Graphics ultCaptureG;bool ultWasFull,ultKeyWasFocused;

    void ScheduleDualFeedFallback(Bitmap frame,string reason,string detail,int observed,bool multi)
    {
        int generation=mpGeneration;
        Bitmap snapshot=null;
        lock(bufLock){if(frame!=null)snapshot=(Bitmap)frame.Clone();}
        var timer=new System.Windows.Forms.Timer();
        timer.Interval=180;
        timer.Tick+=delegate
        {
            timer.Stop();timer.Dispose();
            try
            {
                int now=Environment.TickCount;
                if(generation!=mpGeneration || !enabled || gameMode!=0 || killMethod!=2 ||
                    !MultiplayerAllowed() || unchecked(now-observed)>500)return;
                sigFeedCount++;
                if(PairSuppressed("feed",now)){supFeedCount++;return;}
                lastFeedFireAt=lastTrigger=now;
                Trigger(snapshot,"击杀栏兜底 "+reason+detail,now,multi);
            }
            finally{if(snapshot!=null)snapshot.Dispose();}
        };
        timer.Start();
    }

    bool PairSuppressed(string source,int time)
    {
        if(gameMode!=0 || killMethod!=2 || DUAL_PAIR_MS<=0)return false;
        lock(pairStateLock)
        {
            List<int> mine=source=="mark"?markWait:feedWait,other=source=="mark"?feedWait:markWait;
            mine.RemoveAll(delegate(int t){return unchecked(time-t)>DUAL_PAIR_MS;});
            other.RemoveAll(delegate(int t){return unchecked(time-t)>DUAL_PAIR_MS;});
            if(other.Count>0){other.RemoveAt(0);pairCount++;return true;}
            mine.Add(time);if(mine.Count>32)mine.RemoveAt(0);return false;
        }
    }
    void BuildDeathNegative(Bitmap template)
    {
        List<int> xs=new List<int>(),ys=new List<int>();
        for(int y=2;y<template.Height-2;y+=2)for(int x=2;x<template.Width-2;x+=2)
        {
            Color c=template.GetPixel(x,y);if(Math.Max(c.R,Math.Max(c.G,c.B))>175)continue;
            bool near=false;
            for(int dy=-2;dy<=2 && !near;dy++)for(int dx=-2;dx<=2;dx++)
            {Color n=template.GetPixel(x+dx,y+dy);if(IsDeathWhite(n.R,n.G,n.B)){near=true;break;}}
            if(near){xs.Add(x);ys.Add(y);}
        }
        deathNegX=xs.ToArray();deathNegY=ys.ToArray();
    }
    unsafe double ScoreDeathTitle(Bitmap image)
    {
        if(image==null || !deathReady || deathNegX.Length<30)return 0;
        BitmapData bd=null;double best=0;
        try
        {
            bd=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            for(int oy=-8;oy<=8;oy+=2)for(int ox=-8;ox<=8;ox+=2)
            {
                int hit=0,negative=0;
                for(int i=0;i<deathPtX.Length;i++)
                {
                    int x=deathPtX[i]+ox,y=deathPtY[i]+oy;if(x<0 || y<0 || x>=image.Width || y>=image.Height)continue;
                    byte* q=(byte*)bd.Scan0+(long)y*bd.Stride+x*3;if(IsDeathWhite(q[2],q[1],q[0]))hit++;
                }
                for(int i=0;i<deathNegX.Length;i++)
                {
                    int x=deathNegX[i]+ox,y=deathNegY[i]+oy;if(x<0 || y<0 || x>=image.Width || y>=image.Height)continue;
                    byte* q=(byte*)bd.Scan0+(long)y*bd.Stride+x*3;if(Math.Max(q[2],Math.Max(q[1],q[0]))<=215)negative++;
                }
                if(negative<deathNegX.Length*.65)continue;
                best=Math.Max(best,(double)hit/Math.Max(1,deathPtX.Length));
            }
        }
        finally{if(bd!=null)image.UnlockBits(bd);}
        return best;
    }
    void AtomicConfigWrite(string content)
    {
        lock(cfgIoLock)
        {
            string temp=cfgPath+".tmp-"+Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp,content,new UTF8Encoding(false));
                if(File.Exists(cfgPath))File.Replace(temp,cfgPath,null);else File.Move(temp,cfgPath);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }
}


// One physical press across Raw Input, hook and polling. No keyboard injection.
sealed partial class UltInputLatch
{
    readonly object sync=new object();
    bool held,pending,nativeSeen,pressed;
    int pressAt,nativeAt,lastPressAt;
    string source;
    public bool Native(bool down,int now,bool allowed,string via)
    {
        lock(sync)
        {
            nativeSeen=true;nativeAt=now;
            return Observe(down,false,now,allowed,via);
        }
    }
    public bool Poll(bool down,bool edge,int now,bool allowed)
    {
        lock(sync)
        {
            if(!allowed){pending=false;held=down;return false;}
            if(nativeSeen && unchecked(now-nativeAt)<500)
            {
                // Recover a missed native key-up, without racing a key-down just delivered.
                if(!down && unchecked(now-nativeAt)>=100)held=false;
                return false;
            }
            return Observe(down,edge,now,true,"状态查询");
        }
    }
    bool Observe(bool down,bool edge,int now,bool allowed,string via)
    {
        if(!allowed){pending=false;held=down;return false;}
        if(!down && !edge){held=false;return false;}
        if(held)return false;
        held=down;
        if(pressed && unchecked(now-lastPressAt)<60)return false;
        pressed=true;lastPressAt=pressAt=now;pending=true;source=via;return true;
    }
    public bool Take(int now,out int at,out string via)
    {
        lock(sync)
        {
            at=pressAt;via=source;
            if(!pending)return false;
            pending=false;return unchecked(now-pressAt)>=0 && unchecked(now-pressAt)<=450;
        }
    }
    public void Cancel(){lock(sync)pending=false;}
    public void Synchronize(bool down){lock(sync)held=down;}
}

partial class KillSoundApp
{
    readonly UltInputLatch ultInput=new UltInputLatch();
    int ultAcceptedKeyAt,ultReadyAt,ultLowSince,ultPendingKeyAt,ultReadyContext;
    bool ultReadyValid,ultLowValid,ultPendingX;
    void ResetUltTriggerState(bool preserveInput=false)
    {
        ultReadyValid=ultLowValid=ultPendingX=false;ultReadyAt=ultLowSince=ultPendingKeyAt=0;
        if(!preserveInput && ultInput!=null)ultInput.Cancel();
    }

    bool UltKeyboardAllowed()
    {
        return enabled && ultEnabled && gameMode==0 && !ultSuspended && ultUseKeyTrigger
            && ultUse[ultSkillIndex]==1 && MultiplayerAllowed();
    }

    void AcceptUltNativeKey(bool down,string via)
    {
        int now=Environment.TickCount;bool allowed=UltKeyboardAllowed();
        bool accepted=ultInput.Native(down,now,allowed,via);
        TraceUltNative(down,via,allowed,accepted,now);
        if(accepted){ultKeySw.Restart();ultWake.Set();System.Threading.Interlocked.Increment(ref ultKeyRawHit);}
    }

    bool UltReadyForPress(int now,int press)
    {
        return ultReadyValid && unchecked(now-ultReadyAt)>=0 && unchecked(now-ultReadyAt)<=900
            && (!ultLowValid || unchecked(press-ultLowSince)<=120);
    }

    void ProcessUltFrame(int now,bool urgent,byte[] px,bool key)
    {
        if(ultHud==null)RebuildUltHud();
        double charge,presence;
        bool visible=ultHud.Observe(px,out charge,out presence);ultPresence=presence;ultCharge=visible?charge:-1;
        bool full=visible && charge>=ultFullThr;
        if(!ultRunning)
        {
            if(key && ultUseKeyTrigger)
            {
                ultPendingX=true;
                ultPendingKeyAt=unchecked(now-ultAcceptedKeyAt)>=0 && unchecked(now-ultAcceptedKeyAt)<=450?ultAcceptedKeyAt:now;
                Log("[技能v10.5 按键] 来源="+ultKeyChannel+" 帧龄="+Math.Max(0,unchecked(now-ultHudCaptureAt))+"ms 当前可见="+visible+" 轮廓="+presence.ToString("F2")+" 能量="+(visible?(charge*100).ToString("F0")+"%":"未知")+" 最近满格="+(ultReadyValid?unchecked(now-ultReadyAt)+"ms":"无"));
            }
            if(full)
            {
                ultReadyValid=true;ultReadyAt=now;ultLowValid=false;
            }
            else if(visible && charge<.5)
            {
                if(!ultLowValid){ultLowValid=true;ultLowSince=now;}
                if(unchecked(now-ultLowSince)>200 && !ultPendingX)ultReadyValid=false;
            }
            if(ultReadyValid && unchecked(now-ultReadyAt)>900)ultReadyValid=false;
            ultFullFrames=full?ultFullFrames+1:0;ultArmed=full || ultReadyValid;
            bool recent=UltReadyForPress(now,ultPendingKeyAt);
            bool byKey=ultUseKeyTrigger && ultPendingX && unchecked(now-ultPendingKeyAt)<=450 && (full || recent);
            bool byDrop=!ultUseKeyTrigger && ultWasFull && visible && charge<ultFullThr-ultDropThr;
            if(full)ultWasFull=true;
            if(!visible)ultWasFull=false;
            if(byKey || byDrop)
            {
                int keyAt=ultPendingKeyAt;bool usedGrace=byKey && !full;
                ultRunning=true;ultRunStart=now;ultLastEventAt=now;ultEndFrames=0;ultArmed=false;ultWasFull=false;
                ultRunStartPx=px;ultRunStartPx2=px;ultRunStartRing=RingPixels(px);ultRunStartLum=MeanLumOf(px);
                ResetUltTriggerState();if(byKey)ultAcceptedKeyAt=keyAt;
                StartUltAudio(ultSkillIndex);
                Log("[v10.5] 技能开始："+(byKey?(usedGrace?"按X＋按键前的可靠满格状态（释放瞬间画面已变化）":"按X＋当前满格状态"):"满格后能量下降"));
            }
            else if(ultPendingX)
            {
                // A known cooldown without prior readiness cannot be an accepted release.
                bool cooldown=visible && charge<.35 && !ultReadyValid;
                if(cooldown || unchecked(now-ultPendingKeyAt)>450)
                {
                    ultPendingX=false;SaveUltFailureFrame();
                    Log("[v10.5] 本次X未开播："+(cooldown?"没有按键前的满格证据，当前仍在冷却":"450ms内没有得到有效满格证据")+"；轮廓="+presence.ToString("F2")+" 能量="+(visible?(charge*100).ToString("F0")+"%":"未知"));
                }
            }
            return;
        }
        if(urgent)return;
        // End conditions deliberately identical to v10.4.
        double threshold=Math.Min(ultEmptyPx==null?.08:.10,Math.Max(.03,ultEndThr));
        bool ended=visible && charge>=0 && charge<=threshold && unchecked(now-ultRunStart)>=1200;
        ultEndFrames=ended?ultEndFrames+1:0;
        if(ultEndFrames>=Math.Max(2,ultConfirm))EndUltRun("能量环已耗尽（连续有效新帧）",ultStopVoiceOnEnd==1);
        if(unchecked(now-ultRunLogAt)>=1000)
        {
            ultRunLogAt=now;Log("[技能v10.5] 图标="+(visible?"可见":"隐藏/不匹配")+" 轮廓="+presence.ToString("F2")+" 能量="+(visible?(charge*100).ToString("F0")+"%":"未知")+" 空确认="+ultEndFrames);
        }
    }

}

sealed partial class UltInputLatch
{
    public string State(int now)
    {lock(sync)return "held="+held+" pending="+pending+" nativeAge="+(nativeSeen?unchecked(now-nativeAt).ToString():"none");}
}
sealed class UltInputTrace
{
    public int At;public string Source;public bool Allowed,Accepted,Ctrl,Alt,Shift,Enabled,Suspended;
    public int Mode,SkillUse;public IntPtr Window;
}
partial class KillSoundApp
{
    readonly object ultPollLock=new object();
    readonly System.Collections.Concurrent.ConcurrentQueue<UltInputTrace> ultInputTraces=new System.Collections.Concurrent.ConcurrentQueue<UltInputTrace>();
    int ultTraceSize,ultTraceAt,ultNativeDowns,ultNativeAccepted,ultConsumed,ultInputStatsAt,ultSavedFailures;
    bool ultPollFocused;
    void PollUltReleaseKey()
    {
        lock(ultPollLock)
        {
            short state=GetAsyncKeyState(ultKeyVk);bool down=(state&0x8000)!=0;
            bool allowed=UltKeyboardAllowed();
            if(!allowed){ultPollFocused=false;ultInput.Poll(down,false,Environment.TickCount,false);return;}
            if(!ultPollFocused){ultPollFocused=true;ultInput.Synchronize(down);}
            if(ultInput.Poll(down,(state&1)!=0,Environment.TickCount,true))
            {System.Threading.Interlocked.Increment(ref ultKeyPollHit);ultKeySw.Restart();ultWake.Set();}
        }
    }
    void TraceUltNative(bool down,string source,bool allowed,bool accepted,int now)
    {
        if(!down)return;
        System.Threading.Interlocked.Increment(ref ultNativeDowns);
        if(accepted)System.Threading.Interlocked.Increment(ref ultNativeAccepted);
        int previous=System.Threading.Interlocked.CompareExchange(ref ultTraceAt,0,0);
        if(!accepted && unchecked(now-previous)<800)return;
        if(System.Threading.Interlocked.CompareExchange(ref ultTraceAt,now,previous)!=previous && !accepted)return;
        if(System.Threading.Interlocked.Increment(ref ultTraceSize)>64){System.Threading.Interlocked.Decrement(ref ultTraceSize);return;}
        ultInputTraces.Enqueue(new UltInputTrace {At=now,Source=source,Allowed=allowed,Accepted=accepted,Ctrl=kCtrl,Alt=kAlt,Shift=kShift,Enabled=enabled,Suspended=ultSuspended,Mode=gameMode,SkillUse=ultUse[ultSkillIndex],Window=GetForegroundWindow()});
    }
    void DrainUltInputDiagnostics()
    {
        UltInputTrace item;int count=0;
        while(count++<16 && ultInputTraces.TryDequeue(out item))
        {
            System.Threading.Interlocked.Decrement(ref ultTraceSize);
            StringBuilder cls=new StringBuilder(128);if(item.Window!=IntPtr.Zero)GetClassName(item.Window,cls,128);
            Log("[按键入口v10.6] 时间="+item.At+" 来源="+item.Source+" 收到X=True 门控="+item.Allowed+" 新按下="+item.Accepted+" 修饰键="+(item.Ctrl?"Ctrl ":"")+(item.Alt?"Alt ":"")+(item.Shift?"Shift ":"")+" enabled="+item.Enabled+" 暂停="+item.Suspended+" 模式="+item.Mode+" 技能启用="+item.SkillUse+" 前台类="+cls);
        }
        int now=Environment.TickCount,previous=System.Threading.Interlocked.CompareExchange(ref ultInputStatsAt,0,0);
        if(unchecked(now-previous)<15000 || System.Threading.Interlocked.CompareExchange(ref ultInputStatsAt,now,previous)!=previous)return;
        Log("[按键统计v10.6] 原始键盘消息="+ultRawMsgs+" 原始键事件="+ultKeyRawAll+" 钩子键事件="+ultKeyHookAll+" X原生下="+ultNativeDowns+" X原生接受="+ultNativeAccepted+" 轮询X="+ultKeyPollHit+" 已消费="+ultConsumed+" "+ultInput.State(now));
    }
    void SaveUltFailureFrame()
    {
        byte[] pixels=ultLatestPx;int width=ultW,height=ultH;
        if(pixels==null || pixels.Length!=width*height*3 || System.Threading.Interlocked.Increment(ref ultSavedFailures)>20)return;
        System.Threading.ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string directory=Path.Combine(outDir,"技能按键失败");Directory.CreateDirectory(directory);
                using(Bitmap image=new Bitmap(width,height,PixelFormat.Format24bppRgb))
                {
                    BitmapData data=image.LockBits(new Rectangle(0,0,width,height),ImageLockMode.WriteOnly,PixelFormat.Format24bppRgb);
                    try{for(int y=0;y<height;y++)Marshal.Copy(pixels,y*width*3,new IntPtr(data.Scan0.ToInt64()+(long)y*data.Stride),width*3);}
                    finally{image.UnlockBits(data);}
                    image.Save(Path.Combine(directory,"X未启动_"+DateTime.Now.ToString("HHmmss_fff")+".png"),ImageFormat.Png);
                }
            }
            catch(Exception ex){Log("保存技能局部排查图失败："+ex.Message);}
        });
    }
}

partial class KillSoundApp
{
    ArmorAudio mpKillPlayer;
    readonly object mpAudioConfigLock=new object(),logFlushLock=new object();
    string mpLastAudioRoute="旧播放器";
    int mpAudioFallbackAt;
    long mpCandidateFirst;int mpCandidateSeenAt;

    void WarmMpKillSounds()
    {
        lock(mpAudioConfigLock)
        {
            if(mpKillPlayer==null)mpKillPlayer=new ArmorAudio(delegate(string line){Log(line.Replace("[破甲音频v10.2]","[多人击杀音频v10.7]").Replace("[破甲音频提交v10.2]","[多人击杀音频提交v10.7]"));});
            string[] ordinaryPaths=mpKillSoundMode==1?mpProgressSounds:new[]{mpKillSound};
            int[] ordinaryVolumes=mpKillSoundMode==1?mpProgressVolumes:new[]{mpKillVol};
            var paths=new List<string>(ordinaryPaths){mpHeadshotSound};
            var volumes=new List<int>(ordinaryVolumes){mpHeadshotVolume};
            mpKillPlayer.UpdateBank(paths.ToArray(),volumes.ToArray());
        }
    }

    bool TryMpKillAudio(string file,string label,int volume)
    {
        mpLastAudioRoute="旧播放器";
        if(gameMode!=0 || string.IsNullOrEmpty(label) || !file.EndsWith(".wav",StringComparison.OrdinalIgnoreCase) || (label.IndexOf("击杀",StringComparison.Ordinal)<0 && label.IndexOf("连杀",StringComparison.Ordinal)<0))return false;
        if(!IsConfiguredMpKillSound(file,volume))return false;
        ArmorAudio player=mpKillPlayer;
        if(player!=null && player.TryPlay(file,volume)){mpLastAudioRoute="WASAPI常驻";return true;}
        CancelMpKillAudio();
        mpLastAudioRoute="WinMM兜底（预载/设备未就绪）";
        int now=Environment.TickCount;
        if(unchecked(now-mpAudioFallbackAt)>5000){mpAudioFallbackAt=now;Log("[多人击杀音频v10.7] 常驻播放器未就绪，本次回退原播放器");}
        return false;
    }

    void CancelMpKillAudio(){if(mpKillPlayer!=null)mpKillPlayer.Cancel();}

    void DisposeMpKillAudio(){if(mpKillPlayer!=null)mpKillPlayer.Dispose();}

    static double KillMs(long from,long to){return (to-from)*1000.0/System.Diagnostics.Stopwatch.Frequency;}
}

partial class KillSoundApp
{
    ArmorAudio battleKnockAudio;
    readonly object knockAudioLock=new object();
    int knockFallbackAt;
    string knockAudioRoute="未提交";
    void WarmKnockSound()
    {
        if(string.IsNullOrEmpty(knockSound) || !knockSound.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))return;
        lock(knockAudioLock)
        {
            if(battleKnockAudio==null)battleKnockAudio=new ArmorAudio(delegate(string line){Log(line.Replace("[破甲音频v10.2]","[击倒音频v10.9]").Replace("[破甲音频提交v10.2]","[击倒音频提交v10.9]"));});
            battleKnockAudio.Update(knockSound,knockVol);
        }
    }
    bool TryKnockAudio(string file,string label,int volume)
    {
        if(gameMode!=1 || string.IsNullOrEmpty(label) || label.IndexOf("击倒",StringComparison.Ordinal)<0 || !file.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))return false;
        if(!string.Equals(file,knockSound,StringComparison.OrdinalIgnoreCase) || volume!=knockVol)return false;
        ArmorAudio player=battleKnockAudio;
        if(player!=null && player.TryPlay(file,volume)){knockAudioRoute="WASAPI独立常驻";return true;}
        if(player!=null)player.Cancel();
        knockAudioRoute="WinMM兜底（预载/设备未就绪）";
        int now=Environment.TickCount;if(unchecked(now-knockFallbackAt)>5000){knockFallbackAt=now;Log("[击倒音频v10.9] 独立播放器未就绪，回退原路径；文件="+file);}
        return false;
    }
}

partial class KillSoundApp
{
    ArmorAudio battleKillAudio,battleHeadAudio;
    readonly object battleKillAudioLock=new object();
    int battleKillFallbackAt;
    void WarmBattleKillSound()
    {
        lock(battleKillAudioLock)
        {
            if(!string.IsNullOrEmpty(brHeadshotSound) && brHeadshotSound.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))
            {
                if(battleHeadAudio==null)battleHeadAudio=new ArmorAudio(line=>Log("[战场爆头] "+line));
                battleHeadAudio.Update(brHeadshotSound,brHeadshotVolume);
            }
            if(string.IsNullOrEmpty(brKillSound) || !brKillSound.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))return;
            if(battleKillAudio==null)battleKillAudio=new ArmorAudio(delegate(string line){Log(line.Replace("[破甲音频v10.2]","[战场击杀音频v10.11]").Replace("[破甲音频提交v10.2]","[战场击杀音频提交v10.11]"));});
            battleKillAudio.Update(brKillSound,brKillVol);
        }
    }
    bool TryBattleKillAudio(string file,string label,int volume)
    {
        if(gameMode!=1 || string.IsNullOrEmpty(label) || !file.EndsWith(".wav",StringComparison.OrdinalIgnoreCase) || (label.IndexOf("击杀",StringComparison.Ordinal)<0 && label.IndexOf("连杀",StringComparison.Ordinal)<0))return false;
        bool head=label=="战场爆头击杀" || label=="战场爆头击杀试听";
        if(!string.Equals(file,head?brHeadshotSound:brKillSound,StringComparison.OrdinalIgnoreCase) ||
            volume!=(head?brHeadshotVolume:brKillVol))return false;
        ArmorAudio player=head?battleHeadAudio:battleKillAudio;
        if(player!=null && player.TryPlay(file,volume))return true;
        if(player!=null)player.Cancel();
        int now=Environment.TickCount;
        if(unchecked(now-battleKillFallbackAt)>5000){battleKillFallbackAt=now;Log("[战场击杀音频v10.11] 独立播放器未就绪，回退原路径；文件="+file);}
        return false;
    }
}


enum StartupState { Off, On, Moved }

sealed class StartupRegistration
{
    public const string HostProcessName="击杀音效助手-开机";
    public const string LaunchArgument="--windows-startup";
    internal const string RegistryPath=@"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName="CODM.SoundAssistant";
    readonly string runKeyPath, host;

    public StartupRegistration(string directory) : this(directory,RegistryPath) {}
    internal StartupRegistration(string directory,string registryPath)
    {
        host=Path.Combine(directory,HostProcessName+".exe");
        runKeyPath=registryPath;
    }

    string Command { get { return "\""+host+"\""; } }

    public StartupState Read()
    {
        using(Microsoft.Win32.RegistryKey key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath))
        {
            object command=key==null?null:key.GetValue(ValueName,null,Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames);
            if(command==null)return StartupState.Off;
            return String.Equals(command as string,Command,StringComparison.OrdinalIgnoreCase)?StartupState.On:StartupState.Moved;
        }
    }

    public void Set(bool enabled)
    {
        if(enabled)
        {
            if(!File.Exists(host))throw new FileNotFoundException("缺少开机启动入口，请使用完整程序目录。");
            if(Command.Length>260)throw new InvalidOperationException("程序路径太长，请移到较短的文件夹再启用。");
            using(Microsoft.Win32.RegistryKey key=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runKeyPath))
            {
                if(key==null)throw new InvalidOperationException("无法写入当前用户的启动项。");
                key.SetValue(ValueName,Command,Microsoft.Win32.RegistryValueKind.String);
            }
        }
        else
        {
            using(Microsoft.Win32.RegistryKey key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath,true))
                if(key!=null)key.DeleteValue(ValueName,false);
        }
    }
}


// Main window appearance and Windows startup settings.
partial class KillSoundApp
{
    bool appearanceReady, appearanceLayoutBusy, appearancePageOpen, appearanceAdvanced;
    bool appearanceWallpaperEnabled, appearanceContain;
    int appearanceShade = 62;
    Bitmap appearanceWallpaper, appearanceCache;
    Size appearanceCacheSize;
    Panel appearancePane;
    Button appearanceNav;
    CheckBox appearanceAdvancedCheck, appearanceWallpaperCheck, startupAtLoginCheck;
    Label startupAtLoginStatus;
    bool syncingStartupAtLogin;
    readonly StartupRegistration startupRegistration=new StartupRegistration(Application.StartupPath);
    TrackBar appearanceShadeSlider;
    ComboBox appearanceFit;
    Label appearanceBrand, appearanceSubtitle, appearanceMode, appearancePageTitle, appearancePageDesc, appearanceWallpaperStatus;
    readonly Dictionary<Control, Rectangle> appearanceOriginalBounds = new Dictionary<Control, Rectangle>();
    readonly HashSet<GroupBox> appearanceAdvancedGroups = new HashSet<GroupBox>();
    readonly Dictionary<GroupBox, string> appearanceFullTitles = new Dictionary<GroupBox, string>();
    readonly Color appearanceInk = Color.FromArgb(227, 233, 241);
    readonly Color appearanceMuted = Color.FromArgb(147, 162, 180);
    readonly Color appearanceAccent = Color.FromArgb(91, 202, 210);
    readonly Font appearanceBody = new Font("Microsoft YaHei UI", 10f);
    readonly Font appearanceHeading = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
    readonly Font appearanceSmall = new Font("Microsoft YaHei UI", 9f);
    string AppearanceSettingsPath { get { return Path.Combine(Application.StartupPath, "appearance.ini"); } }
    string AppearanceWallpaperPath { get { return Path.Combine(Application.StartupPath, "界面资源", "壁纸.png"); } }

    void InitializeAppearance()
    {
        SuspendLayout();
        Font = appearanceBody;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(13, 18, 25);
        Text = "CODM 音效助手 v1 · 界面与壁纸";
        MinimumSize = new Size(1100, 740);
        WindowState = FormWindowState.Normal;
        Size area = Screen.FromControl(this).WorkingArea.Size;
        Size = new Size(Math.Min(1440, area.Width), Math.Min(940, area.Height));
        foreach(Control control in Controls)
            if(control is Label && control != lblTitle && control != lblPageHint) control.Visible = false;
        lblTitle.Visible = false; lblPageHint.Visible = false;
        appearanceBrand = AppearanceLabel("CODM", 26, true);
        appearanceSubtitle = AppearanceLabel("SOUND ASSISTANT", 8, false);
        appearanceMode = AppearanceLabel("", 9, false);
        appearancePageTitle = AppearanceLabel("", 23, true);
        appearancePageDesc = AppearanceLabel("", 9, false);
        foreach(Control c in new Control[]{appearanceBrand,appearanceSubtitle,appearanceMode,appearancePageTitle,appearancePageDesc})Controls.Add(c);
        btnPage1.Text = "多人模式";btnPage2.Text = "终极技能";btnPage3.Text = "使命战场";
        btnFull.Text = "全屏";btnTrayBtn.Text = "托盘";btnQuitBtn.Text = "退出";
        foreach(Button b in new[]{btnPage1,btnPage2,btnPage3,btnToggle,btnFull,btnTrayBtn,btnQuitBtn})StyleAppearanceButton(b);
        appearanceNav = MkBtn2("外观与启动", 0, 0, 184, 44, delegate { ShowAppearancePage(); });
        StyleAppearanceButton(appearanceNav);Controls.Add(appearanceNav);
        appearanceAdvancedCheck = new CheckBox();appearanceAdvancedCheck.Text="显示高级校准";
        appearanceAdvancedCheck.AutoSize=false;appearanceAdvancedCheck.ForeColor=appearanceMuted;appearanceAdvancedCheck.BackColor=Color.Transparent;
        Controls.Add(appearanceAdvancedCheck);
        ReadAppearanceSettings();
        appearanceAdvancedCheck.Checked=appearanceAdvanced;
        appearanceAdvancedCheck.CheckedChanged+=delegate { appearanceAdvanced=appearanceAdvancedCheck.Checked;SaveAppearanceSettings();LayoutModernAppearance(); };
        foreach(Panel pane in new[]{pnlMP,pnlUlt,pnlBR})
        {
            pane.BackColor=Color.Transparent;
            foreach(Control c in pane.Controls)
            {
                GroupBox g=c as GroupBox;if(g==null)continue;
                appearanceFullTitles[g]=g.Text;
                string title=g.Text;
                bool advanced=title.Contains("判定方式")||title.Contains("检测框校准")||title.Contains("预留功能")||title.Contains("怎么判定")||title.Contains("标定 +");
                if(advanced)appearanceAdvancedGroups.Add(g);
                g.ForeColor=appearanceInk;g.Text=ShortAppearanceTitle(title);
                g.TextChanged+=delegate {string shortTitle=ShortAppearanceTitle(g.Text);if(g.Text!=shortTitle)g.Text=shortTitle;};
                StyleAppearanceControls(g);
                foreach(Control child in g.Controls)appearanceOriginalBounds[child]=child.Bounds;
            }
        }
        StyleAppearanceControls(grpBottom);
        grpBottom.Text="运行状态";
        foreach(Control c in grpBottom.Controls)if(c is Button){if(c.Text.Contains("逐个"))c.Text="试听全部音效";else if(c.Text.Contains("文件夹"))c.Text="打开日志文件夹";}
        lblBtm.Visible=false;
        if(lblUlt!=null)lblUlt.ForeColorChanged+=delegate {Color c=lblUlt.ForeColor;if(c.GetBrightness()<0.60f)lblUlt.ForeColor=c.R>c.G?Color.FromArgb(246,151,140):Color.FromArgb(101,212,167);};
        appearancePane = new AppearanceSurface(this);appearancePane.AutoScroll=true;Controls.Add(appearancePane);
        BuildAppearancePane();appearancePane.Visible=appearancePageOpen;
        appearanceReady=true;
        btnToggle.TextChanged+=delegate { UpdateAppearanceNavigation(); };
        FormClosed+=delegate { DisposeAppearance(); };
        if(appearanceWallpaperEnabled || File.Exists(AppearanceWallpaperPath))
        {
            bool restoreEnabled=appearanceWallpaperEnabled;
            try { LoadAppearanceWallpaper(AppearanceWallpaperPath, false);appearanceWallpaperCheck.Checked=restoreEnabled; }
            catch { appearanceWallpaperEnabled=false;appearanceWallpaperCheck.Checked=false;appearanceWallpaperStatus.Text="壁纸未能读取，请重新选择图片。"; }
        }
        UpdateAppearanceNavigation();
        LayoutModernAppearance();
        ResumeLayout(true);
    }

    Label AppearanceLabel(string text,float size,bool bold)
    {
        Label label=new Label();label.Text=text;label.Font=new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular);
        label.ForeColor=bold?appearanceInk:appearanceMuted;label.BackColor=Color.Transparent;label.AutoEllipsis=true;return label;
    }
    string ShortAppearanceTitle(string title)
    {
        if(title.Contains("击杀 / 连杀共用"))return "击杀音效";
        if(title.Contains("三杀 BGM"))return "连杀背景音乐";
        if(title.Contains("选哪个终极技能"))return "技能与音频";
        if(title.Contains("手动测试"))return "技能状态与测试";
        if(title.Contains("怎么判定"))return "技能识别说明";
        if(title.Contains("标定 +"))return "技能标定与参数";
        if(title.Contains("战场 · 击杀音效"))return "普通击杀音效";
        if(title.Contains("战场 · 击倒音效"))return "击倒音效";
        if(title.Contains("破甲图标提示"))return "破甲音效与识别区域";
        if(title.Contains("开局倒计时 BGM"))return "开局倒计时 BGM";
        if(title.Contains("检测框校准"))return "检测框校准";
        if(title.Contains("判定方式")||title.Contains("击杀判定"))return "击杀识别方式";
        return title;
    }
    void StyleAppearanceButton(Button button)
    {
        button.FlatStyle=FlatStyle.Flat;button.FlatAppearance.BorderSize=1;
        button.FlatAppearance.BorderColor=Color.FromArgb(52,66,84);
        button.FlatAppearance.MouseOverBackColor=Color.FromArgb(42,56,73);
        button.FlatAppearance.MouseDownBackColor=Color.FromArgb(55,73,92);
        button.BackColor=Color.FromArgb(28,38,51);button.ForeColor=appearanceInk;
        button.Font=appearanceBody;button.UseVisualStyleBackColor=false;button.Cursor=Cursors.Hand;
    }
    void StyleAppearanceControls(Control parent)
    {
        foreach(Control c in parent.Controls)
        {
            Button b=c as Button;if(b!=null){StyleAppearanceButton(b);continue;}
            if(c is GroupBox){StyleAppearanceControls(c);continue;}
            if(c is Label)
            {
                Color old=c.ForeColor;
                c.ForeColor=old.G>old.R*1.25?Color.FromArgb(101,212,167):old.R>old.G*1.35?Color.FromArgb(231,180,110):old.R>=100?appearanceMuted:appearanceInk;
                c.BackColor=Color.Transparent;
                if(c.Font.Size>9.5f)c.Font=appearanceBody;
                ((Label)c).AutoEllipsis=false;
            }
            else if(c is CheckBox || c is RadioButton){c.ForeColor=appearanceInk;c.BackColor=Color.Transparent;c.Font=appearanceBody;}
            else if(c is TextBoxBase || c is ComboBox || c is NumericUpDown || c is ListBox)
            {
                c.BackColor=Color.FromArgb(14,21,30);c.ForeColor=appearanceInk;c.Font=appearanceBody;
                TextBoxBase text=c as TextBoxBase;if(text!=null)text.BorderStyle=BorderStyle.FixedSingle;
            }
            else if(c is TrackBar)c.BackColor=Color.FromArgb(22,30,40);
        }
    }
    void BuildAppearancePane()
    {
        AppearanceCard box=new AppearanceCard(this);box.Text="自定义壁纸";box.SetBounds(16,16,950,340);appearancePane.Controls.Add(box);
        Label hint=AppearanceLabel("选择静态图片作为主窗口背景，设置会自动保存。",10,false);hint.SetBounds(22,48,870,27);box.Controls.Add(hint);
        Button choose=MkBtn2("选择图片…",22,94,142,36,delegate {
            using(OpenFileDialog dialog=new OpenFileDialog())
            {
                dialog.Title="选择主窗口壁纸";dialog.Filter="图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif";
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                try { LoadAppearanceWallpaper(dialog.FileName,true);appearanceWallpaperCheck.Checked=true;SaveAppearanceSettings(); }
                catch(Exception e){MessageBox.Show(this,"无法使用这张图片："+e.Message,"选择壁纸",MessageBoxButtons.OK,MessageBoxIcon.Information);}
            }
        });StyleAppearanceButton(choose);box.Controls.Add(choose);
        Button reset=MkBtn2("恢复默认背景",178,94,152,36,delegate { appearanceWallpaperEnabled=false;appearanceWallpaperCheck.Checked=false;SaveAppearanceSettings();InvalidateAppearanceWallpaper(); });StyleAppearanceButton(reset);box.Controls.Add(reset);
        appearanceWallpaperCheck=new CheckBox();appearanceWallpaperCheck.Text="显示壁纸";appearanceWallpaperCheck.SetBounds(360,100,180,26);appearanceWallpaperCheck.ForeColor=appearanceInk;appearanceWallpaperCheck.BackColor=Color.Transparent;appearanceWallpaperCheck.Checked=appearanceWallpaperEnabled;appearanceWallpaperCheck.Enabled=false;
        appearanceWallpaperCheck.CheckedChanged+=delegate {appearanceWallpaperEnabled=appearanceWallpaperCheck.Checked && appearanceWallpaper!=null;if(appearanceWallpaperStatus!=null&&appearanceWallpaper!=null)appearanceWallpaperStatus.Text=appearanceWallpaperEnabled?"已载入壁纸 · "+appearanceWallpaper.Width+" × "+appearanceWallpaper.Height+" · 静态显示":"壁纸已保存 · 当前未启用";SaveAppearanceSettings();InvalidateAppearanceWallpaper();};box.Controls.Add(appearanceWallpaperCheck);
        Label shade=AppearanceLabel("遮罩强度",10,false);shade.SetBounds(22,163,100,26);box.Controls.Add(shade);
        appearanceShadeSlider=new TrackBar();appearanceShadeSlider.SetBounds(135,155,360,45);appearanceShadeSlider.Minimum=20;appearanceShadeSlider.Maximum=90;appearanceShadeSlider.TickFrequency=10;appearanceShadeSlider.Value=appearanceShade;appearanceShadeSlider.BackColor=Color.FromArgb(22,30,40);
        Label shadeValue=AppearanceLabel(appearanceShade+"%",10,false);shadeValue.SetBounds(515,163,85,26);box.Controls.Add(shadeValue);
        appearanceShadeSlider.ValueChanged+=delegate {appearanceShade=appearanceShadeSlider.Value;shadeValue.Text=appearanceShade+"%";InvalidateAppearanceWallpaper();};
        appearanceShadeSlider.MouseUp+=delegate {SaveAppearanceSettings();};appearanceShadeSlider.KeyUp+=delegate {SaveAppearanceSettings();};box.Controls.Add(appearanceShadeSlider);
        Label fit=AppearanceLabel("显示方式",10,false);fit.SetBounds(22,217,100,26);box.Controls.Add(fit);
        appearanceFit=new ComboBox();appearanceFit.SetBounds(135,212,230,30);appearanceFit.DropDownStyle=ComboBoxStyle.DropDownList;appearanceFit.Items.AddRange(new object[]{"居中填充","完整显示"});appearanceFit.SelectedIndex=appearanceContain?1:0;appearanceFit.BackColor=Color.FromArgb(14,21,30);appearanceFit.ForeColor=appearanceInk;
        appearanceFit.SelectedIndexChanged+=delegate {appearanceContain=appearanceFit.SelectedIndex==1;SaveAppearanceSettings();InvalidateAppearanceWallpaper();};box.Controls.Add(appearanceFit);
        appearanceWallpaperStatus=AppearanceLabel("未选择壁纸 · 当前使用默认深色背景",9,false);appearanceWallpaperStatus.SetBounds(22,271,880,42);box.Controls.Add(appearanceWallpaperStatus);
        AppearanceCard startup=new AppearanceCard(this);startup.Text="开机自启动";
        startup.SetBounds(16,370,950,130);appearancePane.Controls.Add(startup);
        startupAtLoginCheck=new CheckBox {Text="登录 Windows 后自动启动",ForeColor=appearanceInk,BackColor=Color.Transparent,
            Font=appearanceBody,AutoSize=true};
        startupAtLoginCheck.Location=new Point(22,43);
        startup.Controls.Add(startupAtLoginCheck);
        startupAtLoginStatus=AppearanceLabel("",9,false);startupAtLoginStatus.SetBounds(23,79,620,25);
        startup.Controls.Add(startupAtLoginStatus);
        startupAtLoginCheck.CheckedChanged+=SaveStartupAtLogin;

        AppearanceCard note=new AppearanceCard(this);note.Text="使用说明";note.SetBounds(16,514,950,144);appearancePane.Controls.Add(note);
        Label info=AppearanceLabel("支持 PNG、JPG、BMP 和 GIF 静态首帧。\n壁纸会复制到程序目录；移动原图片不会影响显示。\n外观设置独立保存，不会改动音效、检测参数或技能模板。",10,false);info.SetBounds(22,45,900,83);note.Controls.Add(info);
    }
    void ShowAppearancePage()
    {
        ReadStartupAtLogin();
        appearancePageOpen=true;pnlMP.Visible=pnlBR.Visible=pnlUlt.Visible=false;appearancePane.Visible=true;
        UpdateAppearanceNavigation();LayoutModernAppearance();
    }
    void AppearanceAfterShowPage()
    {
        if(!appearanceReady)return;
        appearancePageOpen=false;appearancePane.Visible=false;
        UpdateAppearanceNavigation();LayoutModernAppearance();
    }
    void UpdateAppearanceNavigation()
    {
        if(!appearanceReady)return;
        Button[] buttons={btnPage1,btnPage2,btnPage3,appearanceNav};
        for(int i=0;i<buttons.Length;i++)
        {
            bool selected=appearancePageOpen?i==3:i==curPage;
            buttons[i].BackColor=selected?Color.FromArgb(35,71,82):Color.FromArgb(21,29,40);
            buttons[i].ForeColor=selected?Color.FromArgb(132,230,231):appearanceMuted;
            buttons[i].FlatAppearance.BorderColor=selected?Color.FromArgb(61,135,147):Color.FromArgb(35,45,60);
        }
        string[] titles={"多人模式","终极技能","使命战场"};
        string[] descriptions={"击杀音效与连杀音乐","为每个技能分别设置台词、音乐与参考图","击杀、击倒、破甲音效分别设置"};
        appearancePageTitle.Text=appearancePageOpen?"外观与启动":titles[Math.Max(0,Math.Min(2,curPage))];
        appearancePageDesc.Text=appearancePageOpen?"壁纸与 Windows 登录启动设置":descriptions[Math.Max(0,Math.Min(2,curPage))];
        appearanceMode.Text="当前生效："+(gameMode==1?"使命战场":"多人模式");
        btnToggle.BackColor=Color.FromArgb(40,119,121);btnToggle.ForeColor=Color.White;
    }
    void LayoutModernAppearance()
    {
        if(!appearanceReady || appearanceLayoutBusy)return;
        appearanceLayoutBusy=true;
        try
        {
            int w=ClientSize.Width,h=ClientSize.Height,left=224,content=Math.Max(760,w-left-24),bottom=appearanceAdvanced?196:148;
            appearanceBrand.SetBounds(26,27,175,48);appearanceSubtitle.SetBounds(29,80,176,20);
            btnPage1.SetBounds(20,143,182,46);btnPage2.SetBounds(20,201,182,46);btnPage3.SetBounds(20,259,182,46);appearanceNav.SetBounds(20,331,182,46);
            appearanceAdvancedCheck.SetBounds(26,408,176,30);appearanceMode.SetBounds(26,h-74,182,45);
            appearancePageTitle.SetBounds(left+16,22,Math.Max(250,content-620),48);appearancePageDesc.SetBounds(left+18,76,Math.Max(260,content-80),25);
            btnQuitBtn.SetBounds(w-92,26,70,36);btnTrayBtn.SetBounds(w-170,26,70,36);btnFull.SetBounds(w-248,26,70,36);btnToggle.SetBounds(w-424,24,162,40);
            int top=115,ph=Math.Max(200,h-top-bottom-14);
            foreach(Panel pane in new[]{pnlMP,pnlUlt,pnlBR,appearancePane})pane.SetBounds(left,top,content,ph);
            grpBottom.SetBounds(left+12,h-bottom-4,content-24,bottom-10);
            int gw=grpBottom.ClientSize.Width;
            lblRun.SetBounds(20,43,gw-40,23);lblSlots.SetBounds(20,70,gw-40,19);lblStat.SetBounds(20,91,gw-40,19);lblLast.SetBounds(20,appearanceAdvanced?112:70,gw-40,19);
            lblSlots.Visible=lblStat.Visible=appearanceAdvanced;
            foreach(Label label in new[]{lblRun,lblSlots,lblStat,lblLast}){label.AutoEllipsis=true;label.BackColor=Color.Transparent;label.ForeColor=appearanceMuted;}
            lblRun.ForeColor=appearanceAccent;
            int x=20;
            foreach(Control child in grpBottom.Controls)
            {
                Button b=child as Button;if(b==null)continue;
                int bw=b.Text.Contains("试听")?145:b.Text.Contains("文件夹")?160:117;
                b.SetBounds(x,appearanceAdvanced?139:99,bw,29);x+=bw+8;
            }
            LayoutAppearanceGroups();
            foreach(Control c in appearancePane.Controls)
            {
                GroupBox g=c as GroupBox;if(g==null)continue;g.Width=Math.Max(680,appearancePane.ClientSize.Width-40);
                foreach(Control child in g.Controls)if(child is Label && child.Width>600)child.Width=g.ClientSize.Width-child.Left-22;
            }
            appearancePane.AutoScrollMinSize=new Size(0,675);
            if(appearanceCacheSize!=ClientSize)InvalidateAppearanceWallpaper();
        }
        finally{appearanceLayoutBusy=false;}
    }
    void LayoutAppearanceGroups()
    {
        if(!appearanceReady)return;
        foreach(Panel pane in new[]{pnlMP,pnlUlt,pnlBR})
        {
            pane.SuspendLayout();pane.AutoScrollMinSize=Size.Empty;
            Point scroll=pane.AutoScrollPosition;pane.AutoScrollPosition=Point.Empty;
            int y=14;int width=Math.Max(680,pane.ClientSize.Width-42);
            foreach(Control c in pane.Controls)
            {
                GroupBox g=c as GroupBox;if(g==null)continue;
                bool show=appearanceAdvanced || !appearanceAdvancedGroups.Contains(g);if(g==mpProgressGroup && mpKillSoundMode!=1)show=false;g.Visible=show;
                if(!show)g.SetBounds(14,0,width,g.Height);
                if(!show)continue;
                g.SetBounds(14,y,width,g.Height);LayoutAppearanceCard(g,width);y+=g.Height+16;
            }
            pane.AutoScrollMinSize=new Size(0,y);pane.AutoScrollPosition=new Point(0,Math.Abs(scroll.Y));pane.ResumeLayout(true);
        }
    }
    void LayoutAppearanceCard(GroupBox group,int width)
    {
        var controls=new List<Control>();foreach(Control c in group.Controls)if(appearanceOriginalBounds.ContainsKey(c) && !(group.Name=="gSound" && mpKillSoundMode==1 && mpNormalControls.Contains(c)))controls.Add(c);
        controls.Sort(delegate(Control a,Control b){Rectangle ra=appearanceOriginalBounds[a],rb=appearanceOriginalBounds[b];int diff=ra.Top-rb.Top;return Math.Abs(diff)<=13?ra.Left.CompareTo(rb.Left):diff;});
        // Build original visual rows; reflow each row without changing controls/events/values.
        var rows=new List<List<Control>>();
        foreach(Control c in controls)
        {
            Rectangle r=appearanceOriginalBounds[c];List<Control> row=rows.Count==0?null:rows[rows.Count-1];
            if(row==null || Math.Abs(appearanceOriginalBounds[row[0]].Top-r.Top)>14){row=new List<Control>();rows.Add(row);}row.Add(c);
        }
        int y=48,avail=width-40;
        foreach(List<Control> row in rows)
        {
            row.Sort(delegate(Control a,Control b){return appearanceOriginalBounds[a].Left.CompareTo(appearanceOriginalBounds[b].Left);});
            int x=20,lineHeight=30;
            for(int i=0;i<row.Count;i++)
            {
                Control c=row[i];Rectangle r=appearanceOriginalBounds[c];
                Label help=c as Label;
                if(help!=null && r.Width>480)
                {
                    if(x>20){y+=lineHeight+10;x=20;lineHeight=30;}
                    Size size=TextRenderer.MeasureText(help.Text,help.Font,new Size(avail,1000),TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl);
                    int hh=Math.Max(25,Math.Min(160,size.Height+5));help.SetBounds(20,y,avail,hh);y+=hh+10;continue;
                }
                int cw=r.Width,ch=Math.Max(27,Math.Min(r.Height,140));
                if(c is Label)cw=Math.Max(cw,TextRenderer.MeasureText(c.Text,c.Font).Width+4);
                if(c is CheckBox || c is RadioButton)cw=Math.Max(cw,TextRenderer.MeasureText(c.Text,c.Font).Width+28);
                if(c is TextBox && r.Width>320)cw=Math.Min(Math.Max(300,avail-360),660);
                if(c is TrackBar)cw=Math.Min(360,avail-120);
                if(c is ComboBox)cw=Math.Min(r.Width,Math.Max(240,avail-240));
                if(c is Button)cw=Math.Max(r.Width,(int)TextRenderer.MeasureText(c.Text,c.Font).Width+20);
                cw=Math.Min(cw,avail);
                // Keep small labels and their numeric/input control together across wraps.
                int tokenWidth=cw;
                if(c is Label && i+1<row.Count && (row[i+1] is NumericUpDown || row[i+1] is ComboBox))tokenWidth+=12+Math.Min(appearanceOriginalBounds[row[i+1]].Width,240);
                if(x>20 && x+tokenWidth>width-20){y+=lineHeight+10;x=20;lineHeight=30;}
                c.SetBounds(x,y,cw,ch);x+=cw+12;lineHeight=Math.Max(lineHeight,ch);
            }
            if(x>20)y+=lineHeight+14;
        }
        group.Height=Math.Max(106,y+8);
    }

    void ReadStartupAtLogin()
    {
        syncingStartupAtLogin=true;
        try
        {
            StartupState state=startupRegistration.Read();
            startupAtLoginCheck.Checked=state!=StartupState.Off;
            startupAtLoginCheck.Enabled=true;
            startupAtLoginStatus.Text=state==StartupState.Moved?"启动项指向旧位置。取消勾选后再勾选可更新。":
                state==StartupState.On?"已添加到 Windows 启动项。登录后在系统托盘运行。":"已关闭。";
        }
        catch(Exception ex)
        {
            startupAtLoginCheck.Enabled=false;
            startupAtLoginStatus.Text="无法读取 Windows 启动设置。";
            Log("无法读取开机自启动："+ex.Message);
        }
        finally { syncingStartupAtLogin=false; }
    }

    void SaveStartupAtLogin(object sender, EventArgs args)
    {
        if(syncingStartupAtLogin)return;
        try { startupRegistration.Set(startupAtLoginCheck.Checked); }
        catch(Exception ex)
        {
            Log("无法修改开机自启动："+ex.Message);
            MessageBox.Show(this,ex.Message,"开机自启动",MessageBoxButtons.OK,MessageBoxIcon.Information);
        }
        ReadStartupAtLogin();
    }

    void ReadAppearanceSettings()
    {
        try
        {
            if(!File.Exists(AppearanceSettingsPath))return;
            foreach(string line in File.ReadAllLines(AppearanceSettingsPath,Encoding.UTF8))
            {
                string[] pair=line.Split(new[]{'='},2);if(pair.Length!=2)continue;int value;
                if(pair[0]=="wallpaper")appearanceWallpaperEnabled=pair[1]=="1";
                else if(pair[0]=="shade" && int.TryParse(pair[1],out value))appearanceShade=Math.Max(20,Math.Min(90,value));
                else if(pair[0]=="contain")appearanceContain=pair[1]=="1";
                else if(pair[0]=="advanced")appearanceAdvanced=pair[1]=="1";
            }
        }catch{}
    }
    void SaveAppearanceSettings()
    {
        try
        {
            string text="wallpaper="+(appearanceWallpaperEnabled?"1":"0")+"\r\nshade="+appearanceShade+"\r\ncontain="+(appearanceContain?"1":"0")+"\r\nadvanced="+(appearanceAdvanced?"1":"0")+"\r\n";
            string temp=AppearanceSettingsPath+".tmp";File.WriteAllText(temp,text,new UTF8Encoding(false));
            if(File.Exists(AppearanceSettingsPath))File.Replace(temp,AppearanceSettingsPath,null);else File.Move(temp,AppearanceSettingsPath);
        }catch{}
    }
    void LoadAppearanceWallpaper(string path,bool copy)
    {
        Bitmap next;
        using(FileStream stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
        using(Image image=Image.FromStream(stream,true,true))
        {
            if((long)image.Width*image.Height>64000000)throw new InvalidOperationException("请使用不超过 6400 万像素的图片。");
            double factor=Math.Min(1,2560.0/Math.Max(image.Width,image.Height));
            next=new Bitmap(Math.Max(1,(int)(image.Width*factor)),Math.Max(1,(int)(image.Height*factor)),PixelFormat.Format32bppPArgb);
            using(Graphics g=Graphics.FromImage(next)){g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;g.DrawImage(image,new Rectangle(Point.Empty,next.Size));}
        }
        if(copy)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppearanceWallpaperPath));string temp=AppearanceWallpaperPath+".tmp";next.Save(temp,ImageFormat.Png);
                if(File.Exists(AppearanceWallpaperPath))File.Replace(temp,AppearanceWallpaperPath,null);else File.Move(temp,AppearanceWallpaperPath);
            }
            catch{next.Dispose();throw;}
        }
        Bitmap old=appearanceWallpaper;appearanceWallpaper=next;appearanceWallpaperEnabled=true;if(old!=null)old.Dispose();
        if(appearanceWallpaperStatus!=null)appearanceWallpaperStatus.Text="已载入壁纸 · "+next.Width+" × "+next.Height+" · 静态显示";
        if(appearanceWallpaperCheck!=null){appearanceWallpaperCheck.Enabled=true;appearanceWallpaperCheck.Checked=true;}
        InvalidateAppearanceWallpaper();
    }
    void InvalidateAppearanceWallpaper()
    {
        Bitmap old=appearanceCache;appearanceCache=null;appearanceCacheSize=Size.Empty;if(old!=null)old.Dispose();
        Invalidate(true);
    }
    void EnsureAppearanceCache()
    {
        if(appearanceCache!=null && appearanceCacheSize==ClientSize)return;
        if(ClientSize.Width<1||ClientSize.Height<1)return;
        Bitmap next=new Bitmap(ClientSize.Width,ClientSize.Height,PixelFormat.Format32bppPArgb);
        using(Graphics g=Graphics.FromImage(next))
        {
            g.Clear(Color.FromArgb(13,18,25));
            if(appearanceWallpaperEnabled && appearanceWallpaper!=null)
            {
                double sx=(double)next.Width/appearanceWallpaper.Width,sy=(double)next.Height/appearanceWallpaper.Height;
                double scale=appearanceContain?Math.Min(sx,sy):Math.Max(sx,sy);
                int iw=(int)Math.Ceiling(appearanceWallpaper.Width*scale),ih=(int)Math.Ceiling(appearanceWallpaper.Height*scale);
                g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(appearanceWallpaper,new Rectangle((next.Width-iw)/2,(next.Height-ih)/2,iw,ih));
                using(Brush shade=new SolidBrush(Color.FromArgb(appearanceShade*255/100,9,15,23)))g.FillRectangle(shade,new Rectangle(Point.Empty,next.Size));
            }
            using(Brush side=new SolidBrush(Color.FromArgb(175,12,19,28)))g.FillRectangle(side,0,0,214,next.Height);
            using(Pen line=new Pen(Color.FromArgb(55,70,87)))g.DrawLine(line,214,0,214,next.Height);
        }
        Bitmap old=appearanceCache;appearanceCache=next;appearanceCacheSize=ClientSize;if(old!=null)old.Dispose();
    }
    internal void PaintAppearanceSurface(Graphics g,Control surface)
    {
        EnsureAppearanceCache();if(appearanceCache==null)return;
        Point offset=surface==this?Point.Empty:PointToClient(surface.PointToScreen(Point.Empty));
        g.DrawImageUnscaled(appearanceCache,-offset.X,-offset.Y);
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if(!appearanceReady){base.OnPaintBackground(e);return;}PaintAppearanceSurface(e.Graphics,this);
    }
    void DisposeAppearance()
    {
        if(appearanceCache!=null){appearanceCache.Dispose();appearanceCache=null;}
        if(appearanceWallpaper!=null){appearanceWallpaper.Dispose();appearanceWallpaper=null;}
    }
}

sealed class AppearanceSurface : Panel
{
    readonly KillSoundApp owner;
    public AppearanceSurface(KillSoundApp app){owner=app;DoubleBuffered=true;SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);}
    protected override void OnPaintBackground(PaintEventArgs e){owner.PaintAppearanceSurface(e.Graphics,this);}
}
sealed class AppearanceCard : GroupBox
{
    readonly KillSoundApp owner;
    public AppearanceCard(KillSoundApp app)
    {
        owner=app;SetStyle(ControlStyles.SupportsTransparentBackColor|ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
        BackColor=Color.Transparent;ForeColor=Color.FromArgb(220,230,240);Font=new Font("Microsoft YaHei UI",11f,FontStyle.Bold);
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        owner.PaintAppearanceSurface(e.Graphics,this);
        using(Brush b=new SolidBrush(Color.FromArgb(218,22,30,41)))e.Graphics.FillRectangle(b,ClientRectangle);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        using(Pen p=new Pen(Color.FromArgb(61,76,96)))e.Graphics.DrawRectangle(p,0,0,Math.Max(0,Width-1),Math.Max(0,Height-1));
        TextRenderer.DrawText(e.Graphics,Text,Font,new Rectangle(19,13,Math.Max(1,Width-38),26),ForeColor,TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter);
    }
}

// v1 self-check repair: event cancellation and previously disconnected UI controls.
partial class KillSoundApp
{
    int eventAudioGeneration,icon2AudioGeneration;

    void PlayAutomaticIcon2Music(int generation)
    {
        OnUi(delegate
        {
            if(generation!=icon2AudioGeneration || !icon2Enabled || !BattleAllowed())return;
            PlayIcon2Music();
        });
    }

    void InitializeCommonControlHandlers()
    {
        chkSound.CheckedChanged+=delegate
        {
            if(uiBuilding || !calibReady || soundBoxSyncing)return;
            soundEnabled=chkSound.Checked;
            if(!soundEnabled)CancelEventAudio();
            WriteConfig();
        };
        numSample.ValueChanged+=delegate
        {
            if(uiBuilding || !calibReady || soundBoxSyncing)return;
            mpSampleMs=(int)numSample.Value;
            if(gameMode==0){SAMPLE_MS=mpSampleMs;ApplyTickInterval();}
            WriteConfig();
        };
        chkOverlay.CheckedChanged+=delegate
        {
            if(uiBuilding || !calibReady || soundBoxSyncing)return;
            SetOverlay(chkOverlay.Checked);
        };
    }

    void CancelEventAudio()
    {
        int generation=System.Threading.Interlocked.Increment(ref eventAudioGeneration);
        CancelMpKillAudio();
        if(mpMedalAudio!=null)mpMedalAudio.Cancel();
        if(battleArmorAudio!=null)battleArmorAudio.Cancel();
        if(battleKnockAudio!=null)battleKnockAudio.Cancel();
        if(battleKillAudio!=null)battleKillAudio.Cancel();
        if(battleHeadAudio!=null)battleHeadAudio.Cancel();
        wpfSfxCheckAt=0;wpfSfxLastFile="";wpfSfxCheckLabel="";
        StopIcon2Audio();
        OnUi(delegate
        {
            if(generation!=eventAudioGeneration)return;
            try{if(wpfSfx!=null){wpfSfx.Stop();wpfSfx.Close();wpfSfx=null;}}catch(Exception ex){Log("停止旧音效播放器失败："+ex.Message);}
            try{PlaySound(null,IntPtr.Zero,0);}catch{}
            for(int i=mciAliases.Count-1;i>=0;i--)
            {try{mciSendString("stop "+mciAliases[i],null,0,IntPtr.Zero);mciSendString("close "+mciAliases[i],null,0,IntPtr.Zero);}catch{}}
            mciAliases.Clear();mciTimes.Clear();
        });
    }

    void StopIcon2Audio()
    {
        int generation=System.Threading.Interlocked.Increment(ref icon2AudioGeneration);
        countdownClock.Reset();icon2Present=false;wpfMusicCheckAt=0;icon2MusicPaused=false;
        OnUi(delegate
        {
            if(generation!=icon2AudioGeneration)return;
            try{if(wpfMusic!=null){wpfMusic.Stop();wpfMusic.Close();wpfMusic=null;}}catch(Exception ex){Log("停止图标2音乐失败："+ex.Message);}
            if(!string.IsNullOrEmpty(icon2Alias))
            {try{mciSendString("stop "+icon2Alias,null,0,IntPtr.Zero);mciSendString("close "+icon2Alias,null,0,IntPtr.Zero);}catch{}icon2Alias="";}
        });
    }
}

// The original detector remains the first path. The additional path measures
// thin diagonal strokes locally so enemy labels do not bend the arm statistics.
static class ScopeMarkerVision
{
    static unsafe bool Red(byte* pixels,int stride,int w,int h,int x,int y)
    {
        if(w!=120)x=(x*w+60)/120;
        if(h!=120)y=(y*h+60)/120;
        if((uint)x>=(uint)w || (uint)y>=(uint)h)return false;
        byte* p=pixels+(long)y*stride+x*3;
        return p[2]>=150 && p[2]-p[1]>=55 && p[2]-p[0]>=55;
    }

    public static unsafe bool Marker(Bitmap image,int minimum,int maxCenter,int[] arms,int center)
    {
        double scale=image.Width*image.Height/14400.0;
        for(int k=0;k<4;k++)if(arms[k]<Math.Max(12,minimum*scale))return false;
        if(center>Math.Max(8,maxCenter*scale))return false;
        BitmapData data=null;
        try
        {
            data=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            byte* pixels=(byte*)data.Scan0;
            int[] measured=new int[4];
            bool upperStroke=false;
            for(int k=0;k<4;k++)
            {
                int sx=(k%2==0?-1:1),sy=(k<2?-1:1);
                bool accepted=false;
                for(int shift=-3;shift<=3;shift++)
                {
                    int hits=0,thin=0,run=0,bestRun=0,pixelCount=0,near=0,far=0;
                    for(int radius=20;radius<=44;radius++)
                    {
                        int x=60+sx*radius,y=60+sy*(radius+shift),inside=0,sides=0;
                        for(int j=-3;j<=3;j++)if(Red(pixels,data.Stride,image.Width,image.Height,x,y+sy*j))inside++;
                        for(int j=7;j<=11;j++)
                        {
                            if(Red(pixels,data.Stride,image.Width,image.Height,x,y+sy*j))sides++;
                            if(Red(pixels,data.Stride,image.Width,image.Height,x,y-sy*j))sides++;
                        }
                        bool hit=inside>=2,clean=hit && sides<=4;
                        if(hit){hits++;pixelCount+=inside;if(radius<36)near++;else far++;}
                        if(clean){thin++;run++;if(run>bestRun)bestRun=run;}else run=0;
                    }
                    bool supported=hits>=(k<2?15:12) && near>=4 && far>=4 && pixelCount>=Math.Max(12,minimum);
                    bool shape=thin>=10 && bestRun>=8;
                    if(supported && (k<2 || shape))
                    {
                        accepted=true;measured[k]=Math.Max(measured[k],pixelCount);
                        if(k<2 && thin>=5 && bestRun>=3)upperStroke=true;
                        if(k>=2)break;
                    }
                }
                if(!accepted)return false;
            }
            // Both lower arms and at least one upper arm must be narrow strokes;
            // only one upper arm may be merged into an enemy label.
            if(!upperStroke)return false;
            Array.Copy(measured,arms,4);
            return true;
        }
        finally {if(data!=null)image.UnlockBits(data);}
    }
}

// Extra MP compatibility path. A visible game clock is cached from the existing
// death-title capture; this code adds neither a capture nor a confirmation frame.
partial class KillSoundApp
{
    volatile int aimLiveHudAt;
    bool AimSupplementAllowed(int now)
    {
        int seen=aimLiveHudAt;
        return enabled && gameMode==0 && !deathPresent && seen!=0 && unchecked(now-seen)>=0 && unchecked(now-seen)<=600;
    }
}

static class AimHudVision
{
    struct Glyph {public int X,Y,W,H,N;public double CX{get{return X+W*.5;}}public double CY{get{return Y+H*.5;}}}
    [ThreadStatic]static byte[] mask;
    [ThreadStatic]static int[] queue;
    [ThreadStatic]static List<Glyph> glyphs;
    public static unsafe bool Live(Bitmap image)
    {
        if(image==null || image.Width<100 || image.Height<30)return false;
        int w=image.Width,h=image.Height,total=w*h;
        if(mask==null || mask.Length<total){mask=new byte[total];queue=new int[total];}
        if(glyphs==null)glyphs=new List<Glyph>();else glyphs.Clear();
        BitmapData data=null;
        try
        {
            data=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
            for(int y=0;y<h;y++)for(int x=0;x<w;x++)
            {
                byte* p=(byte*)data.Scan0+(long)y*data.Stride+x*3;
                mask[y*w+x]=(byte)(p[2]>=160 && p[1]>=145 && p[0]<150 && p[2]-p[0]>=50 && p[1]-p[0]>=40 && Math.Abs(p[2]-p[1])<65?1:0);
            }
        }
        finally {if(data!=null)image.UnlockBits(data);}
        for(int i=0;i<total;i++)
        {
            if(mask[i]!=1)continue;
            int head=0,tail=1;queue[0]=i;mask[i]=2;
            int minX=i%w,maxX=minX,minY=i/w,maxY=minY;
            while(head<tail)
            {
                int n=queue[head++],x=n%w,y=n/w;
                minX=Math.Min(minX,x);maxX=Math.Max(maxX,x);minY=Math.Min(minY,y);maxY=Math.Max(maxY,y);
                for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++)
                {
                    int xx=x+dx,yy=y+dy;if((uint)xx>=(uint)w || (uint)yy>=(uint)h)continue;
                    int k=yy*w+xx;if(mask[k]!=1)continue;mask[k]=2;queue[tail++]=k;
                }
            }
            if(tail>=2)glyphs.Add(new Glyph{X=minX,Y=minY,W=maxX-minX+1,H=maxY-minY+1,N=tail});
        }
        double sx=w/360.0,sy=h/110.0,area=sx*sy;
        for(int a=0;a<glyphs.Count;a++)
        {
            Glyph up=glyphs[a];if(!Dot(up,sx,sy,area))continue;
            for(int b=0;b<glyphs.Count;b++)
            {
                Glyph down=glyphs[b];if(down.Y<=up.Y || !Dot(down,sx,sy,area))continue;
                if(Math.Abs(up.CX-down.CX)>Math.Max(2*sx,(up.W+down.W)*.25) || down.CY-up.CY<5*sy || down.CY-up.CY>30*sy)continue;
                double left=Math.Min(up.X,down.X),right=Math.Max(up.X+up.W,down.X+down.W),mid=(up.CY+down.CY)*.5;
                bool haveLeft=false,haveRight=false;
                foreach(Glyph g in glyphs)
                {
                    if(g.N<12*area || g.W<3*sx || g.W>35*sx || g.H<8*sy || g.H>55*sy || g.N>g.W*g.H*.96 || Math.Abs(g.CY-mid)>Math.Max(5*sy,g.H*.4))continue;
                    if(g.X+g.W<=left+sx && left-(g.X+g.W)<=24*sx)haveLeft=true;
                    if(g.X>=right-sx && g.X-right<=24*sx)haveRight=true;
                }
                if(haveLeft && haveRight)return true;
            }
        }
        return false;
    }
    static bool Dot(Glyph g,double sx,double sy,double area)
    {return g.N>=2*area && g.N<=80*area && g.W>=sx && g.H>=sy && g.W<=10*sx && g.H<=10*sy && g.W<=g.H*2.5 && g.H<=g.W*2.5;}
}

static class AimMarkerVision
{
    // Every arm is tested at the same rotation. Rounding is done once at startup.
    static readonly int[][][] taps=BuildTaps();
    static int[][][] BuildTaps()
    {
        int[][][] all=new int[7][][];
        for(int k=0;k<7;k++)
        {
            double angle=(k*4-12)*Math.PI/180,c=Math.Cos(angle),s=Math.Sin(angle);
            all[k]=new int[4][];
            for(int arm=0;arm<4;arm++)
            {
                int sx=arm%2==0?-1:1,sy=arm<2?-1:1;
                double vx=sx*c-sy*s,vy=sx*s+sy*c,nx=-vy/Math.Sqrt(2),ny=vx/Math.Sqrt(2);
                int[] p=new int[33*13*2];int at=0;
                for(int r=20;r<=52;r++)foreach(int offset in new[]{-3,-2,-1,0,1,2,3,-10,-9,-8,8,9,10})
                {p[at++]=(int)Math.Round(60+vx*r+nx*offset);p[at++]=(int)Math.Round(60+vy*r+ny*offset);}
                all[k][arm]=p;
            }
        }
        return all;
    }
    static unsafe bool Ink(byte* pixels,int stride,int w,int h,int x,int y)
    {
        if(w!=120)x=(x*w+60)/120;if(h!=120)y=(y*h+60)/120;
        if((uint)x>=(uint)w || (uint)y>=(uint)h)return false;
        byte* p=pixels+(long)y*stride+x*3;
        return p[2]>=95 && p[2]-p[1]>=25 && (p[2]-p[1])*100>=p[2]*28 && (p[2]-p[0])*100>=p[2]*21 && p[0]-p[1]>=1;
    }
    // A white hitmarker can borrow red chroma from the wall behind it. Test
    // the brightest stroke itself, so the red fringe cannot pass as a kill.
    static unsafe bool HasWhiteCross(byte* pixels,int stride,int w,int h)
    {
        if(WhiteCross(pixels,stride,w,h,3))return true;
        for(int rotation=0;rotation<7;rotation++)if(rotation!=3 && WhiteCross(pixels,stride,w,h,rotation))return true;
        return false;
    }
    static unsafe bool WhiteCross(byte* pixels,int stride,int w,int h,int rotation)
    {
        int whiteArms=0;
        for(int arm=0;arm<4;arm++)
        {
            int[] points=taps[rotation][arm];int whiteRadii=0;
            for(int radius=0;radius<33;radius++)
            {
                int whitePeak=0,redPeak=0;
                for(int j=0;j<7;j++)
                {
                    int i=(radius*13+j)*2,x=points[i],y=points[i+1];
                    if(w!=120)x=(x*w+60)/120;if(h!=120)y=(y*h+60)/120;
                    if((uint)x>=(uint)w || (uint)y>=(uint)h)continue;
                    byte* p=pixels+(long)y*stride+x*3;int r=p[2],g=p[1],b=p[0];
                    if(r>=95 && (r-g)*100<r*24 && (r-b)*100<r*20)whitePeak=Math.Max(whitePeak,r);
                    if(r>=95 && (r-g)*100>=r*28 && (r-b)*100>=r*21 && b>g)redPeak=Math.Max(redPeak,r);
                }
                if(whitePeak>=redPeak+8)whiteRadii++;
            }
            if(whiteRadii>=8)whiteArms++;
        }
        return whiteArms==4;
    }
    public static unsafe bool Marker(Bitmap image,int minimum,int maxCenter,int[] arms,out int center)
    {
        center=0;if(image==null || image.Width<40 || image.Height<40)return false;
        int w=image.Width,h=image.Height;double scale=w*h/14400.0;BitmapData data=null;
        try
        {
            data=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);byte* pixels=(byte*)data.Scan0;
            // Cheap probes keep the full stencil off normal non-marker frames.
            for(int side=-1;side<=1;side+=2)
            {
                int hits=0;
                for(int r=24;r<=52;r+=4)
                {bool hit=false;for(int j=-5;j<=5;j+=5)if(Ink(pixels,data.Stride,w,h,60+side*r,60+r+j))hit=true;if(hit)hits++;}
                if(hits<3)return false;
            }
            int inside=0,outside=0;
            int cx=w/2,cy=h/2;
            for(int y=Math.Max(0,cy-(int)Math.Ceiling(14*h/120.0));y<=Math.Min(h-1,cy+(int)Math.Ceiling(14*h/120.0));y++)
            for(int x=Math.Max(0,cx-(int)Math.Ceiling(14*w/120.0));x<=Math.Min(w-1,cx+(int)Math.Ceiling(14*w/120.0));x++)
            {
                double dx=(x-cx)*120.0/w,dy=(y-cy)*120.0/h;if(Math.Abs(dx)>14 || Math.Abs(dy)>14)continue;
                byte* p=pixels+(long)y*data.Stride+x*3;
                bool red=p[2]>=150 && p[2]-p[1]>=55 && p[2]-p[0]>=55;
                bool pink=p[2]>=95 && p[2]-p[1]>=25 && (p[2]-p[1])*100>=p[2]*28 && (p[2]-p[0])*100>=p[2]*21 && p[0]-p[1]>=1;
                if(!red && !pink)continue;
                if(Math.Abs(dx)<=6 && Math.Abs(dy)<=6)inside++;else outside++;
            }
            int limit=(int)Math.Max(8,maxCenter*scale);
            if(outside>limit || (inside+outside>limit && (inside<8*scale || inside>110*scale)))return false;
            center=inside+outside<=limit?inside+outside:outside;
            for(int rotation=0;rotation<taps.Length;rotation++)
            {
                int[] measured=new int[4];int strong=0;bool pass=true;
                for(int arm=0;arm<4;arm++)
                {
                    int[] p=taps[rotation][arm];int at=0,thin=0,run=0,best=0,count=0;
                    for(int r=20;r<=52;r++)
                    {
                        int core=0,flank=0;
                        for(int j=0;j<13;j++){bool ink=Ink(pixels,data.Stride,w,h,p[at],p[at+1]);at+=2;if(ink){if(j<7)core++;else flank++;}}
                        if(core>=2)count+=core;
                        if(core>=2 && flank<=3){thin++;run++;best=Math.Max(best,run);}else run=0;
                    }
                    if(thin<10 || best<6 || count<Math.Max(24,minimum)){pass=false;break;}
                    if(best>=10)strong++;measured[arm]=count;
                }
                if(pass && strong>=2 && !HasWhiteCross(pixels,data.Stride,w,h)){Array.Copy(measured,arms,4);return true;}
            }
            return false;
        }
        finally {if(data!=null)image.UnlockBits(data);}
    }
}

// Calibration rectangles are immutable snapshots in normalized game-client coordinates.
// Only the editor writes them; capture, overlays and screenshots share the same mapping.
// Pixel coordinates refer to the Windows client, including its desktop origin.
sealed class CalibrationViewport
{
    readonly object gate=new object();
    Rectangle client,local,candidate;
    IntPtr window;
    bool busy,probed;
    int checkedAt;
    public Rectangle Current(Rectangle bounds)
    {lock(gate){if(bounds!=client)return bounds;Rectangle actual=local;actual.Offset(bounds.Location);return actual;}}
    public Rectangle ClientFor(Rectangle content)
    {
        lock(gate){Rectangle actual=local;actual.Offset(client.Location);return actual==content?client:content;}
    }
    public Rectangle Observe(IntPtr handle,Rectangle bounds)
    {
        lock(gate)
        {
            if(client!=bounds || window!=handle)
            {
                client=bounds;window=handle;local=new Rectangle(Point.Empty,bounds.Size);
                candidate=Rectangle.Empty;probed=false;
            }
            int now=Environment.TickCount;
            if(!busy && (!probed || unchecked(now-checkedAt)>=2200))
            {
                checkedAt=now;probed=busy=true;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        if(handle!=IntPtr.Zero && GetForegroundWindow()!=handle)return;
                        using(Bitmap shot=new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format24bppRgb))
                        {
                            using(Graphics g=Graphics.FromImage(shot))g.CopyFromScreen(bounds.Location,Point.Empty,bounds.Size);
                            Rectangle detected=ImageAutoLocator.ContentBounds(shot);
                            lock(gate)if(client==bounds && window==handle && (handle==IntPtr.Zero || GetForegroundWindow()==handle))
                            {
                                // Two observations prevent a fade or a transient panel moving all ROIs.
                                if(Math.Abs(candidate.Left-detected.Left)<=1 && Math.Abs(candidate.Top-detected.Top)<=1 &&
                                    Math.Abs(candidate.Right-detected.Right)<=1 && Math.Abs(candidate.Bottom-detected.Bottom)<=1 &&
                                    (Math.Abs(local.Left-detected.Left)>1 || Math.Abs(local.Top-detected.Top)>1 ||
                                    Math.Abs(local.Right-detected.Right)>1 || Math.Abs(local.Bottom-detected.Bottom)>1))local=detected;
                                candidate=detected;
                            }
                        }
                    }
                    catch(System.ComponentModel.Win32Exception){}catch(ArgumentException){}catch(System.Runtime.InteropServices.ExternalException){}
                    finally{lock(gate)busy=false;}
                });
            }
            Rectangle result=local;result.Offset(bounds.Location);return result;
        }
    }
    public Rectangle FromCapture(IntPtr handle,Rectangle bounds,Bitmap shot)
    {
        Rectangle found=ImageAutoLocator.ContentBounds(shot);
        lock(gate){window=handle;client=bounds;local=candidate=found;probed=true;checkedAt=Environment.TickCount;}
        found.Offset(bounds.Location);return found;
    }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
}
static class CalibrationDpi
{
    [DllImport("user32.dll")]static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")]static extern bool SetProcessDPIAware();
    public static void Initialize()
    {
        try{if(SetProcessDpiAwarenessContext(new IntPtr(-4)))return;}catch(EntryPointNotFoundException){}
        SetProcessDPIAware();
    }
}


sealed class CalibrationProfile
{
    readonly Dictionary<string, RectangleF> regions;
    readonly HashSet<string> clientKeys=new HashSet<string>();
    public bool UsesClient(int mode,string id){return clientKeys.Contains(mode+"."+id);}
    public HashSet<string> ClientKeys(){return new HashSet<string>(clientKeys);}
    public CalibrationProfile(Dictionary<string,RectangleF> source,IEnumerable<string> legacy):this(source)
    {foreach(string key in legacy)if(regions.ContainsKey(key))clientKeys.Add(key);}
    public bool IsEmpty {get{return regions.Count==0;}}
    public CalibrationProfile() { regions=new Dictionary<string,RectangleF>(); }
    public CalibrationProfile(Dictionary<string,RectangleF> source) { regions=new Dictionary<string,RectangleF>(source); }
    public bool TryGet(int mode,string id,out RectangleF rect) { return regions.TryGetValue(mode+"."+id,out rect); }
    public Dictionary<string,RectangleF> Copy() { return new Dictionary<string,RectangleF>(regions); }
    public static RectangleF MarkAspect(RectangleF r,Size from,Size to)
    {
        if(from.IsEmpty || to.IsEmpty)return r;
        float w=(float)(r.Width*((double)from.Width/from.Height)/((double)to.Width/to.Height));
        return new RectangleF(r.X+(r.Width-w)/2,r.Y,w,r.Height);
    }
    public static readonly Size Reference=new Size(16,9);
    public static bool Valid(RectangleF r)
    { return !float.IsNaN(r.X+r.Y+r.Width+r.Height) && !float.IsInfinity(r.X+r.Y+r.Width+r.Height) && r.X>=0 && r.Y>=0 && r.Width>=.002f && r.Height>=.002f && r.Right<=1.00001f && r.Bottom<=1.00001f && r.Width*r.Height<=.25f; }
    public static Rectangle Map(RectangleF r,Rectangle bounds)
    {
        int x=bounds.X+(int)Math.Round(r.X*bounds.Width),y=bounds.Y+(int)Math.Round(r.Y*bounds.Height);
        int right=bounds.X+(int)Math.Round(r.Right*bounds.Width),bottom=bounds.Y+(int)Math.Round(r.Bottom*bounds.Height);
        return Rectangle.FromLTRB(x,y,Math.Max(x+1,right),Math.Max(y+1,bottom));
    }
    public static RectangleF Normalize(Rectangle r,Rectangle bounds)
    { return new RectangleF((float)(r.X-bounds.X)/bounds.Width,(float)(r.Y-bounds.Y)/bounds.Height,(float)r.Width/bounds.Width,(float)r.Height/bounds.Height); }
    public string Serialize()
    {
        StringBuilder s=new StringBuilder("# 本机可视化校准；坐标为游戏画面的比例。0=多人，1=战场。\r\n");
        s.AppendLine("# cal-v2");
        foreach(string key in new SortedSet<string>(clientKeys))s.AppendLine("# client="+key);
        List<string> keys=new List<string>(regions.Keys);keys.Sort(StringComparer.Ordinal);
        foreach(string key in keys){RectangleF r=regions[key];s.AppendLine(key+"="+r.X.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+","+r.Y.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+","+r.Width.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+","+r.Height.ToString("R",System.Globalization.CultureInfo.InvariantCulture));}
        return s.ToString();
    }
    public static CalibrationProfile Parse(string text)
    {
        Dictionary<string,RectangleF> d=new Dictionary<string,RectangleF>();
        bool v2=false;var clientIds=new HashSet<string>();
        foreach(string raw in text.Replace("\r","").Split('\n'))
        {
            string line=raw.Trim();
            if(line=="# cal-v2")v2=true;
            if(line.StartsWith("# client=",StringComparison.Ordinal))clientIds.Add(line.Substring(9));
            if(line.Length==0 || line.StartsWith("#"))continue;
            string[] pair=line.Split('=');if(pair.Length!=2)throw new InvalidDataException("校准文件有不完整的记录");
            string[] parts=pair[1].Split(',');if(parts.Length!=4)throw new InvalidDataException("校准坐标不完整");
            string key=pair[0];if(!System.Text.RegularExpressions.Regex.IsMatch(key,@"^[01]\.(mark|feed[012]|armor|icon2|ult|death|medal|start1|knockhud|hudfeed|hudscore)$"))throw new InvalidDataException("未知校准项目："+key);
            float[] v=new float[4];for(int i=0;i<4;i++)v[i]=float.Parse(parts[i],System.Globalization.CultureInfo.InvariantCulture);
            RectangleF r=new RectangleF(v[0],v[1],v[2],v[3]);
            // A mark is stored about its centre at reference aspect. Its edges
            // can extend beyond that virtual canvas while fitting its real client.
            bool valid=Valid(r);
            if(!valid && v2 && key.EndsWith(".mark",StringComparison.Ordinal) && !clientIds.Contains(key))
            {
                float cx=r.X+r.Width/2;
                valid=cx>=0 && cx<=1 && r.Width>=.002f && r.Width<=1 && r.Height>=.002f &&
                    r.Y>=0 && r.Bottom<=1.00001f && r.Width*r.Height<=.25f;
            }
            if(!valid || d.ContainsKey(key))throw new InvalidDataException("校准范围无效："+key);d.Add(key,r);
        }
        return new CalibrationProfile(d,v2?(IEnumerable<string>)clientIds:d.Keys);
    }
    public static void SaveAtomic(string path,CalibrationProfile profile)
    {
        string text=profile.Serialize();Parse(text);string tmp=path+"."+Guid.NewGuid().ToString("N")+".new";
        try {File.WriteAllText(tmp,text,new UTF8Encoding(true));if(File.Exists(path))File.Replace(tmp,path,path+".bak");else File.Move(tmp,path);}
        finally {if(File.Exists(tmp))File.Delete(tmp);}
    }
}
sealed class CalRegion
{
    public string Id,Name,Hint;public RectangleF Rect,Default,Initial;public bool LegacyMark;public Color Color;
    public override string ToString(){return Name;}
}
partial class KillSoundApp
{
    readonly CalibrationViewport mpViewport=new CalibrationViewport(),brViewport=new CalibrationViewport();
    CalibrationViewport ViewportFor(int mode){return mode==1?brViewport:mpViewport;}
    volatile CalibrationProfile calibrationProfile=new CalibrationProfile();
    volatile bool calibrationEditing;
    bool calBoxesShown;int calOverlayAt;readonly Dictionary<string,IconBoxForm> calBoxes=new Dictionary<string,IconBoxForm>();
    string CalibrationPath {get{return Path.Combine(Application.StartupPath,"本机校准.ini");}}
    Rectangle CalBounds(int mode)
    {Rectangle b=mode==1?battleBounds:mpBounds;return b.IsEmpty?Screen.PrimaryScreen.Bounds:b;}
    Rectangle CalResolve(int mode,string id,Rectangle original)
    {
        RectangleF r;CalibrationProfile p=calibrationProfile;
        if(p==null || !p.TryGet(mode,id,out r))return original;
        Rectangle bounds=CalBounds(mode);
        if(p.UsesClient(mode,id))bounds=ViewportFor(mode).ClientFor(bounds);
        else if(id=="mark")r=CalibrationProfile.MarkAspect(r,CalibrationProfile.Reference,bounds.Size);
        Rectangle mapped=CalibrationProfile.Map(r,bounds);
        if(!bounds.Contains(mapped) && id=="mark"){
            mapped.X=Math.Max(bounds.Left,Math.Min(bounds.Right-mapped.Width,mapped.X));
            mapped.Y=Math.Max(bounds.Top,Math.Min(bounds.Bottom-mapped.Height,mapped.Y));
        }
        return mapped;
    }
    bool CalHas(int mode,string id){RectangleF r;return calibrationProfile!=null && !calibrationProfile.IsEmpty && calibrationProfile.TryGet(mode,id,out r);}
    bool CalHasFeed(int mode){return CalHas(mode,"feed0") || CalHas(mode,"feed1") || (mode==0 && CalHas(mode,"feed2"));}
    Rectangle DefaultKnockRect(){return CalibrationProfile.Map(HudKnockDetector.DefaultRegion,CalBounds(1));}
    Rectangle CalKnockRect(){return CalResolve(1,HudKnockDetector.RegionId,DefaultKnockRect());}
    Rectangle CalArmorRect(){return CalResolve(1,"armor",BattleRect(iconRoiX,iconRoiY,iconRoiW,iconRoiH));}
    Rectangle DefaultCountdownRect(){return CalibrationProfile.Map(CountdownOneDetector.DefaultRegion,CalBounds(1));}
    Rectangle CalIcon2Rect(){return CalResolve(1,CountdownOneDetector.RegionId,DefaultCountdownRect());}
    Rectangle CalUltRect(){return CalResolve(0,"ult",MpRect(ultX,ultY,ultW,ultH));}
    Rectangle CalDeathRect(){return CalResolve(0,"death",MpRect(deathReplayX,deathReplayY,deathReplayW,deathReplayH));}
    int CalMpFeedWidth(){return shiftDetectEnabled?Math.Max(mpFeedW,victimX+victimW-mpFeedX):mpFeedW;}
    Rectangle CalFeedOriginal(int mode,int slot)
    {return mode==1?BattleRect(brFeedX,brSlotY[slot]-6,brFeedW,brRowH+14):MpRect(mpFeedX,mpSlotY[slot],CalMpFeedWidth(),mpRowH);}
    Rectangle CalFeedRect(int mode,int slot){return CalResolve(mode,"feed"+slot,CalFeedOriginal(mode,slot));}
    void LoadCalibration()
    {
        if(!File.Exists(CalibrationPath))return;
        try {CalibrationProfile next=CalibrationProfile.Parse(File.ReadAllText(CalibrationPath,Encoding.UTF8));calibrationProfile=next;}
        catch(Exception e){Log("本机校准未加载，保留原坐标："+e.Message);}
    }
    List<CalRegion> CalRegions(int mode,bool defaults)
    {
        List<CalRegion> list=new List<CalRegion>();Rectangle bounds=CalBounds(mode);RectangleF custom;
        Action<string,string,string,Rectangle,Color> add=delegate(string id,string name,string hint,Rectangle rect,Color color)
        {
            RectangleF standard=CalibrationProfile.Normalize(rect,bounds),value=standard;
            if(!defaults && calibrationProfile!=null && calibrationProfile.TryGet(mode,id,out custom))
                value=CalibrationProfile.Normalize(CalResolve(mode,id,rect),bounds);
            list.Add(new CalRegion{Id=id,Name=name,Hint=hint,Default=standard,Rect=value,Initial=value,LegacyMark=id=="mark" && calibrationProfile.UsesClient(mode,id),Color=color});
        };
        Rectangle mark=CalDefaultMarkRect(mode);
        add("mark","击杀红叉","对准准星，框住完整四条红叉。拖角可等比例调整大小。",mark,Color.Cyan);
        if(mode==0)for(int i=0;i<mpSlotCount;i++)
            add("feed"+i,"备用击杀栏 · 第"+(i+1)+"行","仅使用击杀栏判定时生效。框住整行消息，第1行是最新消息。",CalFeedOriginal(mode,i),Color.Gold);
        if(mode==1)
        {
            add(HudKnockDetector.RegionId,"击倒 / 个人淘汰提示","两条判定共用截图区域，请保留完整提示。",DefaultKnockRect(),Color.Red);
            add("armor","破甲图标","框住破甲提示出现的位置；范围尽量小，不要包含其他提示。",BattleRect(iconRoiX,iconRoiY,iconRoiW,iconRoiH),Color.Orange);
            add(CountdownOneDetector.RegionId,"开局倒计时","把「部署倒数」标题和下方的「1」一起框住。",DefaultCountdownRect(),Color.Magenta);
        }
        else
        {
            add("hudfeed","本人击杀栏（红叉兜底）","框住本人击杀消息，保留名字与击杀图标。",CalibrationProfile.Map(MpHudFeedRegion,bounds),Color.Goldenrod);
            add("hudscore","得分提示（红叉兜底）","对应加分文字的取样位置。",CalibrationProfile.Map(MpHudScoreRegion,bounds),Color.LightGreen);
            add(MpMedalDetector.RegionId,"主勋章","框中心对准主勋章，给弹出时放大的轮廓留出边。",DefaultMedalRect(),Color.MediumPurple);
            add("ult","终极技能","紧贴技能图标和能量环；此位置供当前各技能识别使用。",MpRect(ultX,ultY,ultW,ultH),Color.MediumSpringGreen);
            add("death","阵亡回放标题","对准阵亡回放标题所在区域，保持标题完整；在死亡回放截图上调整。",MpRect(deathReplayX,deathReplayY,deathReplayW,deathReplayH),Color.LightSkyBlue);
        }
        return list;
    }
    Rectangle CalOriginalBattleMarkRect(){return CalDefaultMarkRect(1);}
    Rectangle CalDefaultMarkRect(int mode)
    {
        Rectangle b=CalBounds(mode);double sx=(double)b.Width/battleReferenceW,sy=(double)b.Height/battleReferenceH;
        int w=Math.Max(40,(int)Math.Round(markW*sy)),h=Math.Max(40,(int)Math.Round(markH*sy));
        return new Rectangle(b.X+b.Width/2+(int)(markOffX*sx)-w/2,b.Y+b.Height/2+(int)(markOffY*sy)-h/2,w,h);
    }
    void CalCommit(int mode,List<CalRegion> regions,Size imageSize)
    {
        string error=CalibrationEditor.Validate(regions);if(error!=null)throw new InvalidDataException(error);
        CalibrationProfile disk=File.Exists(CalibrationPath)?CalibrationProfile.Parse(File.ReadAllText(CalibrationPath,Encoding.UTF8)):new CalibrationProfile();
        var values=disk.Copy();var legacy=disk.ClientKeys();bool changed=false;
        foreach(CalRegion r in regions)
        {
            if(r.Rect==r.Initial)continue;
            RectangleF before,current;
            if(disk.TryGet(mode,r.Id,out current)!=calibrationProfile.TryGet(mode,r.Id,out before) ||
                current!=before || disk.UsesClient(mode,r.Id)!=calibrationProfile.UsesClient(mode,r.Id))
                throw new InvalidOperationException("此框已在其他位置修改，原文件保留。请重新打开校准。");
            changed=true;string key=mode+"."+r.Id;legacy.Remove(key);
            if(r.Rect==r.Default)values.Remove(key);
            else values[key]=r.Id=="mark"?CalibrationProfile.MarkAspect(r.Rect,imageSize,CalibrationProfile.Reference):r.Rect;
        }
        if(!changed){calibrationProfile=disk;return;}
        var next=new CalibrationProfile(values,legacy);CalibrationProfile.SaveAtomic(CalibrationPath,next);calibrationProfile=next;
        iconSpot=Rectangle.Empty;countdownClock.Reset();icon2Present=false;
        ResetDetectionState();CalUpdateLegacyUi();
        Log("已保存"+(mode==1?"战场":"多人")+"可视化校准；扫描与显示使用相同区域。文件："+CalibrationPath);
    }
    void InitializeCalibrationUi()
    {
        foreach(int mode in new[]{0,1})
        {
            int selectedMode=mode;Panel panel=mode==1?pnlBR:pnlMP;
            GroupBox card=MkGroup(panel,"图片定位与手动调整",14,0,980,124);
            card.Controls.Add(MkBtn2("打开可视化校准",20,35,190,34,delegate {BeginCalibration(selectedMode);}));
            Label help=new Label();help.Text="打开截图自动找图标，或直接画新框；核对后保存。多人、战场分别保存。";help.SetBounds(225,40,700,28);card.Controls.Add(help);card.BringToFront();
        }
        CalUpdateLegacyUi();FormClosed+=delegate {foreach(IconBoxForm box in calBoxes.Values)box.Dispose();};
    }
    void CalUpdateLegacyUi()
    {
        Action<string,bool> toggle=delegate(string name,bool blocked)
        {
            var field=GetType().GetField(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
            if(field==null)return;object value=field.GetValue(this);Control control=value as Control;
            if(control!=null)control.Enabled=!blocked;
            Array array=value as Array;if(array!=null)foreach(object item in array){Control c=item as Control;if(c!=null)c.Enabled=!blocked;}
        };
        foreach(string n in new[]{"numFeedX","numFeedW","numRowY","numRowH"})toggle(n,CalHasFeed(0));
        foreach(string n in new[]{"numBrFeedX","numBrFeedW","numBrRowY","numBrRowH"})toggle(n,CalHasFeed(1));
        foreach(string n in new[]{"numIconX","numIconY","numIconW","numIconH"})toggle(n,CalHas(1,"armor"));
        foreach(string n in new[]{"numUltX","numUltY","numUltW","numUltH"})toggle(n,CalHas(0,"ult"));
    }
    void BeginCalibration(int mode)
    {
        if(calibrationEditing)return;calibrationEditing=true;bool resume=enabled;enabled=false;
        StopModeAudio("进入可视化校准");SetBox(false);SyncBoxChecks();ResetDetectionState();
        try
        {
            Rectangle originalBounds=CalBounds(mode);
            using(CalibrationEditor editor=new CalibrationEditor(mode,CalRegions(mode,false),originalBounds.Size))
            {
                editor.CaptureRequested=delegate
                {
                    IntPtr h=GetForegroundWindow();StringBuilder cls=new StringBuilder(128);GetClassName(h,cls,128);
                    if(h==IntPtr.Zero || IsIconic(h) || cls.ToString().IndexOf("UnityWndClass",StringComparison.OrdinalIgnoreCase)<0)
                        throw new InvalidOperationException("请在倒计时内切回游戏画面，再重新截取。");
                    RECT rect;POINT pt=new POINT();if(!GetClientRect(h,out rect) || !ClientToScreen(h,ref pt))throw new InvalidOperationException("无法读取游戏窗口。");
                    Rectangle bounds=new Rectangle(pt.X,pt.Y,rect.Right-rect.Left,rect.Bottom-rect.Top);
                    if(bounds.Width<640 || bounds.Height<480 || !SystemInformation.VirtualScreen.Contains(bounds))throw new InvalidOperationException("请让游戏窗口完整显示在屏幕内。");
                    Bitmap shot=new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format24bppRgb);
                    try {using(Graphics g=Graphics.FromImage(shot))g.CopyFromScreen(bounds.Location,Point.Empty,bounds.Size);}
                    catch {shot.Dispose();throw;}
                    Rectangle content=ViewportFor(mode).FromCapture(h,bounds,shot);
                    if(mode==1)battleBounds=content;else mpBounds=content;
                    editor.RefreshGeometry(CalRegions(mode,false),content.Size);
                    Rectangle crop=content;crop.Offset(-bounds.X,-bounds.Y);
                    if(crop.Size==shot.Size)return shot;
                    try{return shot.Clone(crop,PixelFormat.Format24bppRgb);}finally{shot.Dispose();}
                };
                editor.SaveRequested=delegate {CalCommit(mode,editor.Regions,editor.ImageSize);};
                editor.ShowDialog(this);
            }
        }
        catch(Exception e){MessageBox.Show(this,e.Message,"可视化校准",MessageBoxButtons.OK,MessageBoxIcon.Information);}
        finally
        {
            ResetDetectionState();countdownClock.Reset();icon2Present=false;iconSpot=Rectangle.Empty;
            calibrationEditing=false;enabled=resume && !IsDisposed && !Disposing;if(!IsDisposed)btnToggle.Text=enabled?"⏸ 停止检测":"▶ 开始检测";FlushLog();
        }
    }
    void CalSetBoxes(bool show)
    {
        calBoxesShown=show && !calibrationEditing;calOverlayAt=0;
        if(!calBoxesShown){foreach(IconBoxForm b in calBoxes.Values)b.Hide();HideUltBox();}
        else
        {
            boxShownAt=Environment.TickCount;
            gameRectChecked=-99999;Rectangle bounds=GetCaptureRect();
            bounds=ViewportFor(gameMode).Current(bounds);
            if(gameMode==1)battleBounds=bounds;else mpBounds=bounds;
            CalUpdateBoxes();
        }
    }
    void CalUpdateBoxes()
    {
        if(!calBoxesShown || calibrationEditing)return;int now=Environment.TickCount;
        if(boxShownAt!=0 && unchecked(now-Math.Max(boxShownAt,lastCalibTouch))>15*60*1000){CalSetBoxes(false);SyncBoxChecks();return;}
        if(calOverlayAt!=0 && unchecked(now-calOverlayAt)<150)return;calOverlayAt=now;
        List<CalRegion> regions=CalRegions(gameMode,false);HashSet<string> used=new HashSet<string>();Rectangle bounds=CalBounds(gameMode);
        foreach(CalRegion r in regions)
        {
            used.Add(r.Id);IconBoxForm b;
            if(!calBoxes.TryGetValue(r.Id,out b)){b=new IconBoxForm(false,false,r.Color);calBoxes.Add(r.Id,b);}
            b.title=r.Name;Rectangle actual=CalibrationProfile.Map(r.Rect,bounds);b.SetRoi(actual.X,actual.Y,actual.Width,actual.Height);b.extra="实际扫描区域";
            if(!b.Visible)b.Show();b.Pump();
        }
        foreach(var p in calBoxes)if(!used.Contains(p.Key))p.Value.Hide();
    }
    void CalSaveScreenshot(string why)
    {
        try
        {
            Rectangle bounds=CalBounds(gameMode);
            using(Bitmap image=new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format24bppRgb))
            {
                using(Graphics g=Graphics.FromImage(image))
                {
                    g.CopyFromScreen(bounds.Location,Point.Empty,bounds.Size);
                    foreach(CalRegion r in CalRegions(gameMode,false))DrawCalibBox(g,CalibrationProfile.Map(r.Rect,new Rectangle(Point.Empty,bounds.Size)),r.Color,r.Name);
                }
                Directory.CreateDirectory(outDir);string file=Path.Combine(outDir,"校准截图_"+DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+".png");image.Save(file,ImageFormat.Png);calibShotCount++;
                ShowCalibPreview(new Bitmap(image),file);Log("校准截图已保存（与扫描区域一致）："+file);
            }
        }catch(Exception e){Log("校准截图失败："+e.Message);}FlushLog();
    }
    // Custom feed rows are sampled independently but normalized to the original
    // detector's layout, so thresholds and name/icon geometry stay unchanged.
    void CalCopyRow(Bitmap source,Rectangle sourceOrigin,Rectangle actual,Graphics target,Rectangle destination)
    {
        Rectangle crop=new Rectangle(actual.X-sourceOrigin.X,actual.Y-sourceOrigin.Y,actual.Width,actual.Height);
        if(!new Rectangle(Point.Empty,source.Size).Contains(crop))throw new InvalidOperationException("校准区域超出抓屏范围");
        if(actual.Size==destination.Size)target.DrawImage(source,destination,crop,GraphicsUnit.Pixel);
        else {target.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;target.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;target.DrawImage(source,destination,crop,GraphicsUnit.Pixel);}
    }
    void CalCaptureMpFeed(bool wantMark,Rectangle mr,int capW,int feedH)
    {
        Rectangle union=CalFeedRect(0,0);for(int i=1;i<slotCount;i++)union=Rectangle.Union(union,CalFeedRect(0,i));if(wantMark)union=Rectangle.Union(union,mr);
        union=IncludeMpMedalCapture(union);
        if(!CalBounds(0).Contains(union))throw new InvalidOperationException("校准范围超出游戏窗口");
        lock(bufLock)
        {
            mergeBuf=GetBuf(ref mergeBuf,ref mergeG,union.X,union.Y,union.Width,union.Height);mergeRect=union;
            mpMedalShared=mpMedalRequested && union.Contains(mpMedalRect);
            if(wantMark)CopyNormalized(mergeBuf,union,mr,markW,markH,ref markBuf,ref markG);
            if(feedBuf==null || feedBuf.Width!=capW || feedBuf.Height!=feedH){if(feedG!=null)feedG.Dispose();if(feedBuf!=null)feedBuf.Dispose();feedBuf=new Bitmap(capW,feedH,PixelFormat.Format24bppRgb);feedG=Graphics.FromImage(feedBuf);}
            feedG.Clear(Color.Black);
            for(int i=0;i<slotCount;i++)CalCopyRow(mergeBuf,union,CalFeedRect(0,i),feedG,new Rectangle(0,slotY[i]-slotY[0],capW,ROW_H));
            lastMergeMs=(int)mergeSw.ElapsedMilliseconds;mergeSeqPublished=++mergeSeq;
        }
    }
}

sealed class CalibrationEditor : Form
{
    public readonly List<CalRegion> Regions;
    public Func<Bitmap> CaptureRequested;public Action SaveRequested;
    readonly CalibrationCanvas canvas;readonly ListBox list;readonly Label detail,status;readonly Timer countdown;
    readonly Dictionary<string,RectangleF> initial=new Dictionary<string,RectangleF>();
    readonly int autoMode;public string TemplateRoot=AppDomain.CurrentDomain.BaseDirectory;bool autoBusy,standaloneMode;Button captureButton,saveButton;Label bottomNote;
    int seconds;bool capturing;double ownerOpacity=1,editorOpacity=1;
    public CalibrationEditor(int mode,List<CalRegion> regions,Size gameSize)
    {
        autoMode=mode;Regions=regions;foreach(CalRegion r in regions)initial[r.Id]=r.Rect;
        Text=(mode==1?"使命战场":"多人模式")+" · 图片定位与手动校准";StartPosition=FormStartPosition.CenterParent;
        Rectangle work=Screen.FromPoint(Cursor.Position).WorkingArea;
        Size=new Size(Math.Min(1320,work.Width-24),Math.Min(850,work.Height-35));MinimumSize=new Size(Math.Min(900,Screen.FromPoint(Cursor.Position).WorkingArea.Width),Math.Min(600,Screen.FromPoint(Cursor.Position).WorkingArea.Height));BackColor=Color.FromArgb(16,23,32);ForeColor=Color.White;Font=new Font("Microsoft YaHei UI",10);KeyPreview=true;
        Panel top=new Panel{Dock=DockStyle.Top,Height=128};Controls.Add(top);
        Label title=new Label{Text="打开截图自动找图标；也可选左侧项目直接画框。方向键微调，Shift + 方向键快调。",AutoSize=false};title.SetBounds(16,10,1100,25);top.Controls.Add(title);
        Button capture=Button("截取游戏画面（3秒后）",16,43,225,delegate {StartCapture();});top.Controls.Add(capture);captureButton=capture;
        Button open=Button("打开游戏截图",244,43,145,delegate {OpenImage();});top.Controls.Add(open);
        top.Controls.Add(Button("自动定位图标",397,43,145,delegate {StartAutoLocate();}));
        top.Controls.Add(Button("直接画一个新框",550,43,170,delegate {if(canvas.HasImage && canvas.Selected!=null){canvas.BeginDraw(null);status.Text="在图中按住鼠标画出新框；Esc取消画框。";}}));
        top.Controls.Add(Button("裁剪游戏区域",728,43,155,delegate {StartCrop();}));
        status=new Label{Text="校准期间已暂停识别。先截取画面，或打开无缩放、无裁剪的游戏截图。",AutoSize=false};status.SetBounds(16,90,1240,30);top.Controls.Add(status);
        Panel bottom=new Panel{Dock=DockStyle.Bottom,Height=62};Controls.Add(bottom);
        Button save=Button("保存并应用",16,13,155,delegate {Save();});bottom.Controls.Add(save);saveButton=save;
        Button cancel=Button("取消，不保存",183,13,155,delegate {DialogResult=DialogResult.Cancel;Close();});bottom.Controls.Add(cancel);CancelButton=cancel;
        Label note=new Label{Text="各行分别调整，行号从上到下排列。保存后自动恢复之前的检测状态。",AutoSize=false};note.SetBounds(354,19,820,30);bottom.Controls.Add(note);bottomNote=note;
        Panel side=new Panel{Dock=DockStyle.Left,Width=280,Padding=new Padding(12)};Controls.Add(side);
        list=new ListBox{Dock=DockStyle.Top,Height=248,BackColor=Color.FromArgb(25,36,48),ForeColor=Color.White,BorderStyle=BorderStyle.FixedSingle,ItemHeight=32};side.Controls.Add(list);
        detail=new Label{AutoSize=false,Top=265,Left=12,Width=254,Height=170,ForeColor=Color.Silver};side.Controls.Add(detail);
        side.Controls.Add(Button("撤销此框本次修改",12,445,252,delegate {if(canvas.Selected!=null){canvas.Selected.Rect=initial[canvas.Selected.Id];canvas.Invalidate();UpdateDetail();}}));
        side.Controls.Add(Button("此框恢复原配置",12,489,252,delegate {if(canvas.Selected!=null){canvas.Selected.Rect=canvas.Selected.Default;canvas.Invalidate();UpdateDetail();}}));
        canvas=new CalibrationCanvas(regions);Controls.Add(canvas);
        top.Dock=bottom.Dock=side.Dock=DockStyle.None;side.AutoScroll=true;
        Action layout=delegate {int w=ClientSize.Width,h=ClientSize.Height;top.SetBounds(0,0,w,128);bottom.SetBounds(0,h-62,w,62);side.SetBounds(0,128,280,h-190);canvas.SetBounds(280,128,w-280,h-190);};
        Resize+=delegate {layout();};layout();
        canvas.ImageSize=gameSize;canvas.Changed=delegate {if(canvas.Selected!=null)list.SelectedItem=canvas.Selected;UpdateDetail();};
        foreach(CalRegion r in regions)list.Items.Add(r);
        list.SelectedIndexChanged+=delegate {canvas.Selected=list.SelectedItem as CalRegion;canvas.Invalidate();UpdateDetail();};if(list.Items.Count>0)list.SelectedIndex=0;
        countdown=new Timer{Interval=1000};countdown.Tick+=delegate {if(--seconds<=0){countdown.Stop();FinishCapture();}};
        KeyDown+=delegate(object sender,KeyEventArgs e)
        {
            if(e.KeyCode==Keys.Left || e.KeyCode==Keys.Right || e.KeyCode==Keys.Up || e.KeyCode==Keys.Down)
            {canvas.Nudge(e.KeyCode,e.Shift?10:1);e.Handled=true;e.SuppressKeyPress=true;}
        };
    }
    Button Button(string text,int x,int y,int w,Action action)
    {Button b=new Button{Text=text,BackColor=Color.FromArgb(38,67,80),ForeColor=Color.White,FlatStyle=FlatStyle.Flat};b.SetBounds(x,y,w,35);b.Click+=delegate {action();};return b;}
    void UpdateDetail()
    {
        CalRegion r=canvas.Selected;if(r==null)return;Rectangle p=CalibrationProfile.Map(r.Rect,new Rectangle(Point.Empty,canvas.ImageSize));
        detail.Text=r.Hint+"\n\n当前画面："+canvas.ImageSize.Width+" × "+canvas.ImageSize.Height+"\n位置："+p.X+", "+p.Y+"\n大小："+p.Width+" × "+p.Height+"\n彩色框就是保存后实际扫描区域。"+(r.Id=="ult"?"\n\n改框后请用本机画面重标满格/空参考。":"");
    }
    void StartCapture()
    {
        if(capturing)return;capturing=true;seconds=3;status.Text="请切回游戏，3秒后自动截取。";
        editorOpacity=Opacity;if(Owner!=null){ownerOpacity=Owner.Opacity;Owner.Opacity=0;}
        Opacity=0;countdown.Start();
    }
    void FinishCapture()
    {
        bool captured=false;
        try {if(CaptureRequested==null)throw new InvalidOperationException("截屏不可用");canvas.SetImage(CaptureRequested());captured=true;UpdateDetail();}
        catch(Exception e){status.Text=e.Message;}
        finally {RestoreAfterCapture();Activate();}
        if(captured)StartAutoLocate();
    }
    void RestoreAfterCapture(){if(!capturing)return;capturing=false;if(Owner!=null && !Owner.IsDisposed)Owner.Opacity=ownerOpacity;if(!IsDisposed)Opacity=editorOpacity;}
    void OpenImage()
    {
        using(OpenFileDialog d=new OpenFileDialog{Title="选择完整游戏画面（不要裁剪）",Filter="游戏截图|*.png;*.jpg;*.jpeg;*.bmp"})
        {
            if(d.ShowDialog(this)!=DialogResult.OK)return;
            try {LoadScreenshot(d.FileName);StartAutoLocate();}
            catch(Exception e){MessageBox.Show(this,e.Message,"无法打开截图");}
        }
    }
    void Save()
    {
        if(autoBusy){status.Text="请等待图片定位完成后再保存。";return;}
        if(!canvas.HasImage){status.Text="请先截取或打开游戏画面，再校准保存。";return;}
        string error=Validate(Regions);if(error!=null){status.Text=error;return;}
        try {if(SaveRequested!=null)SaveRequested();DialogResult=DialogResult.OK;Close();}
        catch(Exception e){status.Text="保存未完成，原设置仍有效："+e.Message;}
    }
    protected override bool ProcessCmdKey(ref Message message,Keys keyData)
    {
        Keys key=keyData&Keys.KeyCode;
        if(key==Keys.Escape && canvas!=null && canvas.DrawArmed){canvas.CancelDraw();status.Text="已取消画框。";return true;}
        if(autoBusy && (key==Keys.Left || key==Keys.Right || key==Keys.Up || key==Keys.Down))return true;
        if(canvas!=null && (key==Keys.Left || key==Keys.Right || key==Keys.Up || key==Keys.Down))
        {canvas.Nudge(key,(keyData&Keys.Shift)!=0?10:1);return true;}
        return base.ProcessCmdKey(ref message,keyData);
    }
    public Size ImageSize {get{return canvas.ImageSize;}}
    void SetEditorImage(Bitmap image)
    {
        Size previous=canvas.ImageSize;
        foreach(CalRegion r in Regions)if(r.Id=="mark")
        {
            r.Default=CalibrationProfile.MarkAspect(r.Default,previous,image.Size);
            if(!r.LegacyMark)
            {
                r.Rect=CalibrationProfile.MarkAspect(r.Rect,previous,image.Size);
                r.Initial=CalibrationProfile.MarkAspect(r.Initial,previous,image.Size);
                initial[r.Id]=r.Initial;
            }
        }
        canvas.SetImage(image);
    }
    public void RefreshGeometry(List<CalRegion> latest,Size gameSize)
    {
        foreach(CalRegion r in Regions)
        {
            CalRegion next=latest.Find(delegate(CalRegion item){return item.Id==r.Id;});
            if(next==null)continue;
            if(r.Rect==r.Initial)r.Rect=next.Rect;
            r.Default=next.Default;r.Initial=next.Rect;initial[r.Id]=next.Rect;
        }
        canvas.ImageSize=gameSize;
    }
    public void ConfigureStandalone(string root)
    {TemplateRoot=root;standaloneMode=true;captureButton.Enabled=false;saveButton.Text="保存到MOD";bottomNote.Text="保存前需退出MOD，重启后生效；终极技能改框后需重标定。";status.Text="图片定位工具不会启动游戏识别或播放音频。";}
    public void LoadScreenshot(string path)
    {
        using(Image image=Image.FromFile(path))
        {if(image.Width<640 || image.Height<480)throw new InvalidDataException("请选择完整游戏截图，至少640×480。");if(image.Width>10000||image.Height>10000)throw new InvalidDataException("截图过大，请使用原始游戏分辨率的截图。");using(Bitmap raw=ImageAutoLocator.Copy24(image)){Rectangle content=ImageAutoLocator.ContentBounds(raw);SetEditorImage(raw.Clone(content,PixelFormat.Format24bppRgb));}}
        status.Text="图片已就绪，按实际宽高定位；若含桌面或标题栏，请先裁剪游戏区域。";UpdateDetail();
    }
    void StartCrop()
    {
        if(!canvas.HasImage||autoBusy)return;
        canvas.BeginDraw(delegate(RectangleF area){using(Bitmap image=canvas.Snapshot()){Rectangle crop=CalibrationProfile.Map(area,new Rectangle(Point.Empty,image.Size));if(crop.Width<640||crop.Height<480){status.Text="裁剪区域至少640×480，请保留完整游戏画面。";return;}SetEditorImage(image.Clone(crop,PixelFormat.Format24bppRgb));}status.Text="游戏区域已裁剪，请重新自动定位或手动核对各框。";UpdateDetail();});status.Text="在截图中画出完整游戏区域，排除桌面和标题栏；Esc取消。";
    }
    public void StartAutoLocate()
    {
        if(autoBusy)return;if(!canvas.HasImage){status.Text="请先打开截图或截取游戏画面。";return;}
        autoBusy=true;saveButton.Enabled=false;canvas.Enabled=false;foreach(Control button in captureButton.Parent.Controls)if(button is Button)button.Enabled=false;status.Text="正在寻找截图中实际出现的图标，未找到的框保持原样…";
        Bitmap snapshot=canvas.Snapshot();string root=TemplateRoot;List<string> ids=new List<string>();foreach(CalRegion region in Regions)ids.Add(region.Id);
        var positions=new Dictionary<string,RectangleF>();foreach(CalRegion r in Regions)positions[r.Id]=r.Rect;
        System.Threading.Tasks.Task.Factory.StartNew(delegate {return ImageAutoLocator.LocateWithRegions(snapshot,autoMode,root,ids,positions);}).ContinueWith(delegate(System.Threading.Tasks.Task<List<AutoCalMatch>> task)
        {
            if(IsDisposed||!IsHandleCreated){snapshot.Dispose();return;}
            try{BeginInvoke((MethodInvoker)delegate
            {
                try
                {
                    if(IsDisposed)return;
                    if(task.IsFaulted)throw task.Exception.GetBaseException();
                    if(task.Result.Count==0){status.Text="当前截图未找到可靠图标。请选择提示出现时的截图，或选左侧项目后直接画框。";return;}
                    using(AutoCalReview review=new AutoCalReview(snapshot,task.Result))if(review.ShowDialog(this)==DialogResult.OK)
                    {foreach(AutoCalMatch match in review.Approved){CalRegion target=Regions.Find(delegate(CalRegion r){return r.Id==match.Id;});if(target!=null)target.Rect=CalibrationProfile.Normalize(match.Pixels,new Rectangle(Point.Empty,snapshot.Size));}canvas.Invalidate();UpdateDetail();status.Text="已套用 "+review.Approved.Count+" 个候选。核对彩色框后保存；终极技能需重标满格/空参考。";}
                }
                catch(Exception error){status.Text="自动定位未完成，原坐标仍保留："+error.Message;}
                finally{snapshot.Dispose();autoBusy=false;if(!IsDisposed){saveButton.Enabled=true;canvas.Enabled=true;foreach(Control button in captureButton.Parent.Controls)if(button is Button)button.Enabled=true;captureButton.Enabled=!standaloneMode;}}
            });}catch(InvalidOperationException){snapshot.Dispose();}
        });
    }
    public static string Validate(List<CalRegion> regions)
    {
        RectangleF previous=RectangleF.Empty;
        foreach(CalRegion r in regions)
        {
            if(r.Rect==r.Initial && !CalibrationProfile.Valid(r.Rect))continue;
            if(!CalibrationProfile.Valid(r.Rect))return r.Name+"超出画面或范围太大，请缩小并移回画面。";
            float w=r.Rect.Width*2560,h=r.Rect.Height*1440;
            if(r.Id.StartsWith("feed"))
            {
                if(w<100 || h<16 || h>180)return r.Name+"需要包含完整一行消息，高度不能覆盖多行。";
                if(!previous.IsEmpty && (r.Rect.Top<=previous.Top || previous.Bottom-r.Rect.Top>Math.Min(previous.Height,r.Rect.Height)*.35f))return "消息行重叠过多，请按第1、2、3行从上到下排列，只保留少量边缘留白。";
                previous=r.Rect;
            }
            if(r.Id=="mark" && (w<40 || h<40 || w>360 || h>360))return "击杀框尺寸请保持在40～360参考像素之间。";
            if((r.Id=="armor" || r.Id==MpMedalDetector.RegionId || r.Id==HudKnockDetector.RegionId || r.Id==CountdownOneDetector.RegionId || r.Id=="ult") && (w<32 || h<32))return r.Name+"太小，无法包含完整图标。";
        }
        return null;
    }
    protected override void Dispose(bool disposing)
    {if(disposing){if(countdown!=null)countdown.Dispose();RestoreAfterCapture();}base.Dispose(disposing);}
}
sealed class CalibrationCanvas : Control
{
    public readonly List<CalRegion> Regions;public CalRegion Selected;public Action Changed;public Size ImageSize=new Size(1920,1080);
    Bitmap picture;bool dragging,resizing,drawing,drawArmed;Action<RectangleF> drawCallback;RectangleF draftDraw;PointF start;RectangleF before;
    public bool HasImage {get{return picture!=null;}}
    public bool DrawArmed {get{return drawArmed;}}
    public Bitmap Snapshot(){if(picture==null)throw new InvalidOperationException("没有截图");return ImageAutoLocator.Copy24(picture);}
    public void BeginDraw(Action<RectangleF> callback){drawCallback=callback;drawArmed=true;drawing=false;Cursor=Cursors.Cross;Focus();}
    public void CancelDraw(){drawCallback=null;drawArmed=drawing=false;Capture=false;Cursor=Cursors.Default;Invalidate();}
    public CalibrationCanvas(List<CalRegion> regions)
    {Regions=regions;DoubleBuffered=true;BackColor=Color.FromArgb(8,12,18);TabStop=true;}
    public void SetImage(Bitmap image){Bitmap old=picture;picture=image;ImageSize=image.Size;if(old!=null)old.Dispose();Invalidate();}
    public RectangleF View
    {
        get {float scale=Math.Min((ClientSize.Width-24f)/Math.Max(1,ImageSize.Width),(ClientSize.Height-24f)/Math.Max(1,ImageSize.Height));scale=Math.Max(.01f,scale);float w=ImageSize.Width*scale,h=ImageSize.Height*scale;return new RectangleF((ClientSize.Width-w)/2,(ClientSize.Height-h)/2,w,h);}
    }
    RectangleF Display(RectangleF r){RectangleF v=View;return new RectangleF(v.X+r.X*v.Width,v.Y+r.Y*v.Height,r.Width*v.Width,r.Height*v.Height);}
    PointF Normal(Point p){RectangleF v=View;return new PointF((p.X-v.X)/v.Width,(p.Y-v.Y)/v.Height);}
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);RectangleF view=View;
        if(picture==null){using(Brush b=new SolidBrush(Color.Silver))e.Graphics.DrawString("先截取游戏画面，或打开游戏截图",Font,b,30,30);return;}
        e.Graphics.DrawImage(picture,view);
        if(drawing){RectangleF d=Display(draftDraw);using(Pen p=new Pen(Color.White,2)){p.DashStyle=System.Drawing.Drawing2D.DashStyle.Dash;e.Graphics.DrawRectangle(p,d.X,d.Y,d.Width,d.Height);}}
        foreach(CalRegion r in Regions)
        {
            RectangleF rect=Display(r.Rect);bool selected=r==Selected;
            using(Pen pen=new Pen(r.Color,selected?3:1))e.Graphics.DrawRectangle(pen,rect.X,rect.Y,rect.Width,rect.Height);
            using(Brush bg=new SolidBrush(Color.FromArgb(200,0,0,0)))using(Brush fg=new SolidBrush(r.Color))
            {
                SizeF size=e.Graphics.MeasureString(r.Name,Font);float ty=Math.Max(view.Y,rect.Y-size.Height-2);
                e.Graphics.FillRectangle(bg,rect.X,ty,size.Width+5,size.Height);e.Graphics.DrawString(r.Name,Font,fg,rect.X+2,ty);
                if(selected)e.Graphics.FillRectangle(fg,rect.Right-5,rect.Bottom-5,10,10);
            }
        }
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);if(e.Button!=MouseButtons.Left || picture==null)return;Focus();
        if(drawArmed){if(!View.Contains(e.Location))return;start=Normal(e.Location);drawing=true;draftDraw=new RectangleF(start.X,start.Y,0,0);Capture=true;return;}
        if(Selected!=null)
        {
            RectangleF d=Display(Selected.Rect);resizing=Math.Abs(e.X-d.Right)<=12 && Math.Abs(e.Y-d.Bottom)<=12;
            if(!resizing && !d.Contains(e.Location))Selected=null;
        }
        if(Selected==null)for(int i=Regions.Count-1;i>=0;i--)if(Display(Regions[i].Rect).Contains(e.Location)){Selected=Regions[i];break;}
        if(Selected==null)return;start=Normal(e.Location);before=Selected.Rect;dragging=true;Capture=true;if(Changed!=null)Changed();Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(drawing){PointF at=Normal(e.Location);at.X=Math.Max(0,Math.Min(1,at.X));at.Y=Math.Max(0,Math.Min(1,at.Y));draftDraw=RectangleF.FromLTRB(Math.Min(start.X,at.X),Math.Min(start.Y,at.Y),Math.Max(start.X,at.X),Math.Max(start.Y,at.Y));Invalidate();return;}
        if(!dragging || Selected==null)return;PointF p=Normal(e.Location);float dx=p.X-start.X,dy=p.Y-start.Y;RectangleF r=before;
        if(resizing)
        {
            r.Width=Math.Max(8f/ImageSize.Width,before.Width+dx);r.Height=Math.Max(8f/ImageSize.Height,before.Height+dy);
            if(Selected.Id=="mark"){float factor=Math.Max(r.Width/before.Width,r.Height/before.Height);factor=Math.Min(factor,Math.Min((1-r.X)/before.Width,(1-r.Y)/before.Height));r.Width=before.Width*factor;r.Height=before.Height*factor;}
            r.Width=Math.Min(1-r.X,r.Width);r.Height=Math.Min(1-r.Y,r.Height);
        }
        else {r.X=Math.Max(0,Math.Min(1-r.Width,before.X+dx));r.Y=Math.Max(0,Math.Min(1-r.Height,before.Y+dy));}
        Selected.Rect=r;Invalidate();if(Changed!=null)Changed();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(drawing){RectangleF rect=draftDraw;Action<RectangleF> callback=drawCallback;CancelDraw();if(rect.Width*ImageSize.Width>=8 && rect.Height*ImageSize.Height>=8){if(callback!=null)callback(rect);else if(Selected!=null){Selected.Rect=rect;if(Changed!=null)Changed();}}Invalidate();return;}
        dragging=false;resizing=false;Capture=false;
    }
    public void Nudge(Keys key,int pixels)
    {
        if(Selected==null || picture==null)return;RectangleF r=Selected.Rect;
        if(key==Keys.Left)r.X-=pixels/(float)ImageSize.Width;if(key==Keys.Right)r.X+=pixels/(float)ImageSize.Width;
        if(key==Keys.Up)r.Y-=pixels/(float)ImageSize.Height;if(key==Keys.Down)r.Y+=pixels/(float)ImageSize.Height;
        r.X=Math.Max(0,Math.Min(1-r.Width,r.X));r.Y=Math.Max(0,Math.Min(1-r.Height,r.Y));Selected.Rect=r;Invalidate();if(Changed!=null)Changed();
    }
    protected override void OnResize(EventArgs e){base.OnResize(e);Invalidate();}
    protected override void Dispose(bool disposing){if(disposing && picture!=null)picture.Dispose();base.Dispose(disposing);}
}

sealed class AutoCalMatch
{
    public string Id,Name,Detail;public Rectangle Pixels;public double Score;public bool Selected=true;
}
static class ImageAutoLocator
{
    sealed class Pixels
    {
        public readonly int W,H;public readonly byte[] Data;
        public Pixels(Bitmap b){W=b.Width;H=b.Height;Data=new byte[W*H*3];BitmapData d=b.LockBits(new Rectangle(0,0,W,H),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);try{for(int y=0;y<H;y++)Marshal.Copy(new IntPtr(d.Scan0.ToInt64()+(long)y*d.Stride),Data,y*W*3,W*3);}finally{b.UnlockBits(d);}}
        public bool Gold(int x,int y){if(x<0||y<0||x>=W||y>=H)return false;int i=(y*W+x)*3;return Data[i+2]>=190 && Data[i+1]>=150 && Data[i+2]-Data[i]>=40 && Data[i+1]-Data[i]>=22 && Math.Abs(Data[i+2]-Data[i+1])<85;}
        public double Lum(int x,int y){if(x<0||y<0||x>=W||y>=H)return 0;int i=(y*W+x)*3;return .114*Data[i]+.587*Data[i+1]+.299*Data[i+2];}
    }
    public static Bitmap Copy24(Image image)
    {Bitmap b=new Bitmap(image.Width,image.Height,PixelFormat.Format24bppRgb);using(Graphics g=Graphics.FromImage(b))g.DrawImage(image,new Rectangle(0,0,b.Width,b.Height));return b;}
    static string TemplatePath(string root,string key,string fallback)
    {string file=Path.Combine(root,"config.ini"),value=fallback;if(File.Exists(file))foreach(string raw in File.ReadAllLines(file,Encoding.UTF8)){string line=raw.Split('#')[0].Trim();int eq=line.IndexOf('=');if(eq>0&&line.Substring(0,eq).Trim()==key){string next=line.Substring(eq+1).Trim();if(next.Length>0)value=next;}}return Path.IsPathRooted(value)?value:Path.Combine(root,value);}
    public static unsafe Rectangle ContentBounds(Bitmap image)
    {
        int w=image.Width,h=image.Height;
        var bits=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try{
        IntPtr origin=bits.Scan0;int stride=bits.Stride;
        Func<int,int,bool> darkAt=delegate(int x,int y){
            byte* rgb=(byte*)origin+y*stride+x*3;return 114*rgb[0]+587*rgb[1]+299*rgb[2]<7000;};
        int top=0,bottom=h-1,left=0,right=w-1;
        Func<int,bool> row=delegate(int y){int dark=0,n=0;for(int x=0;x<w;x+=Math.Max(1,w/200)){n++;if(darkAt(x,y))dark++;}return dark>=n*.995;};
        Func<int,bool> col=delegate(int x){int dark=0,n=0;for(int y=top;y<=bottom;y+=Math.Max(1,h/160)){n++;if(darkAt(x,y))dark++;}return dark>=n*.995;};
        while(top<h/5 && row(top))top++;while(bottom>h*4/5 && row(bottom))bottom--;
        while(left<w/5 && col(left))left++;while(right>w*4/5 && col(right))right--;
        if(top==h/5||bottom==h*4/5||left==w/5||right==w*4/5)return new Rectangle(0,0,w,h);
        if(top<3)top=0;if(h-1-bottom<3)bottom=h-1;if(left<3)left=0;if(w-1-right<3)right=w-1;
        // Only symmetric near-black bars are removed without user input.
        // Desktops, title bars and dark game panels require explicit cropping.
        if(Math.Abs(top-(h-1-bottom))>Math.Max(4,h*.01)){top=0;bottom=h-1;}
        if(Math.Abs(left-(w-1-right))>Math.Max(4,w*.01)){left=0;right=w-1;}
        return Rectangle.FromLTRB(left,top,right+1,bottom+1);
        }finally{image.UnlockBits(bits);}
    }
    public static List<AutoCalMatch> Locate(Bitmap original,int mode,string root,IEnumerable<string> requested)
    {return LocateWithRegions(original,mode,root,requested,null);}
    public static List<AutoCalMatch> LocateWithRegions(Bitmap original,int mode,string root,IEnumerable<string> requested,Dictionary<string,RectangleF> current)
    {
        if(original.Width<640||original.Height<480)throw new InvalidDataException("请选择完整游戏截图，至少640×480。");
        HashSet<string> ids=new HashSet<string>(requested);List<AutoCalMatch> found=new List<AutoCalMatch>();
        // Preserve enough vertical pixels on ultrawide images; width-only shrinking
        // makes small HUD icons disappear even when the source screenshot is sharp.
        double factor=Math.Min(1,Math.Max(1280.0/original.Width,720.0/original.Height));int width=Math.Max(1,(int)Math.Round(original.Width*factor)),height=Math.Max(1,(int)Math.Round(original.Height*factor));
        using(Bitmap image=new Bitmap(width,height,PixelFormat.Format24bppRgb))
        {
            using(Graphics g=Graphics.FromImage(image)){g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;g.DrawImage(original,new Rectangle(0,0,width,height));}
            if(mode==0 && ids.Contains("ult")){AutoCalMatch ult=FindUltimate(image,new Pixels(image),root);if(ult!=null)found.Add(ult);}

            if(mode==1 && ids.Contains("armor"))FindBlueArmor(found,image);
            if(mode==1 && ids.Contains(CountdownOneDetector.RegionId))FindCountdownOne(found,image);
            if(mode==0 && ids.Contains("death"))FindDeath(found,image,root);
            if(mode==1 && ids.Contains(HudKnockDetector.RegionId))FindHudKnock(found,image);
        }
        foreach(AutoCalMatch m in found)
        {
            int x=(int)Math.Round(m.Pixels.X/factor),y=(int)Math.Round(m.Pixels.Y/factor),right=(int)Math.Round(m.Pixels.Right/factor),bottom=(int)Math.Round(m.Pixels.Bottom/factor);
            m.Pixels=Rectangle.Intersect(new Rectangle(0,0,original.Width,original.Height),Rectangle.FromLTRB(x,y,right,bottom));
        }
        Rectangle source=new Rectangle(Point.Empty,original.Size);
        RectangleF marker=new RectangleF(.5f-60f/2560,.5f-60f/1440,120f/2560,120f/1440),medalArea=MpMedalDetector.DefaultRegion,custom;
        marker=CalibrationProfile.MarkAspect(marker,CalibrationProfile.Reference,source.Size);
        if(current!=null && current.TryGetValue("mark",out custom))marker=custom;
        if(current!=null && current.TryGetValue("medal",out custom))medalArea=custom;
        if(ids.Contains("mark")){AutoCalMatch mark=FindMarker(original,mode,CalibrationProfile.Map(marker,source));if(mark==null){
            using(Bitmap reduced=new Bitmap(width,height,PixelFormat.Format24bppRgb)){
                using(Graphics gg=Graphics.FromImage(reduced)){gg.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;gg.DrawImage(original,new Rectangle(0,0,width,height));}
                mark=FindLegacyMarker(reduced);
                if(mark!=null)mark.Pixels=CalibrationProfile.Map(CalibrationProfile.Normalize(mark.Pixels,new Rectangle(Point.Empty,reduced.Size)),source);
            }
        }if(mark!=null)found.Add(mark);}
        if(mode==0 && (ids.Contains("hudfeed") || ids.Contains("hudscore")))
            FindHudRegions(original,source,ids,current,found);
        if(mode==0 && ids.Contains("medal")){AutoCalMatch medal=FindMedal(original,CalibrationProfile.Map(medalArea,source));if(medal!=null)found.Add(medal);}
        return found;
    }
    static void FindBlueArmor(List<AutoCalMatch> matches, Bitmap image)
    {
        Rectangle bounds=new Rectangle(0,0,image.Width,image.Height);
        Rectangle search=Rectangle.FromLTRB(image.Width/3,image.Height/3,image.Width*3/4,image.Height*3/4);
        using (Bitmap crop=image.Clone(search,PixelFormat.Format24bppRgb))
        {
            Rectangle location;
            double score=new BlueArmorDetector().Find(crop,image.Size,search.Location,out location);
            if (score<BlueArmorDetector.HitScore) return;
            location.Offset(search.Location);
            location.Inflate(Math.Max(12,location.Width/2),Math.Max(12,location.Height/2));
            matches.Add(new AutoCalMatch{Id="armor",Name="破甲图标",Pixels=Rectangle.Intersect(bounds,location),
                Score=score,Detail="新版浅蓝裂甲，两侧护甲与中央裂缝匹配"});
        }
    }

    static AutoCalMatch FindLegacyMarker(Bitmap image)
    {
        double scale=(double)image.Height/1440;double best=0;Rectangle result=Rectangle.Empty;int[] arms=new int[4];int center;
        foreach(double f in new[]{.8,1.0,1.25,1.5,1.9})
        {int size=Math.Max(40,(int)Math.Round(120*scale*f));for(int dy=-4;dy<=4;dy+=4)for(int dx=-4;dx<=4;dx+=4)
         {Rectangle r=new Rectangle(image.Width/2-size/2+dx,image.Height/2-size/2+dy,size,size);if(!new Rectangle(0,0,image.Width,image.Height).Contains(r))continue;
          using(Bitmap crop=image.Clone(r,PixelFormat.Format24bppRgb))if(MultiplayerVision.Marker(crop,40,30,arms,out center)){double score=1.0/(1+Math.Abs(f-1)*.1);if(score>best){best=score;result=r;}}}}
        return result.IsEmpty?null:new AutoCalMatch{Id="mark",Name="击杀红叉",Pixels=result,Score=best,Detail="四臂结构通过；仅在截图出现击杀红叉时定位"};
    }
    static void FindHudRegions(Bitmap image,Rectangle bounds,HashSet<string> ids,Dictionary<string,RectangleF> current,List<AutoCalMatch> found)
    {
        RectangleF feed=KillSoundApp.MpHudFeedRegion,score=KillSoundApp.MpHudScoreRegion,saved;
        if(current!=null && current.TryGetValue("hudfeed",out saved))feed=saved;
        if(current!=null && current.TryGetValue("hudscore",out saved))score=saved;
        Rectangle f=CalibrationProfile.Map(feed,bounds),s=CalibrationProfile.Map(score,bounds);
        if(!bounds.Contains(f) || !bounds.Contains(s))return;
        foreach(string id in new[]{"hudfeed","hudscore"})
        {
            if(!ids.Contains(id))continue;
            bool isFeed=id=="hudfeed",done=false;
            for(int step=0;step<=5 && !done;step++)
            for(int dy=-step;dy<=step && !done;dy++)for(int dx=-step;dx<=step && !done;dx++)
            {
                if(Math.Max(Math.Abs(dx),Math.Abs(dy))!=step)continue;
                Rectangle box=ProbeBox(isFeed?f:s,(int)Math.Round(dx*image.Width/120.0),(int)Math.Round(dy*image.Height/135.0));
                if(!bounds.Contains(box))continue;
                var sample=MpHudKillVision.Scan(image,isFeed?box:f,isFeed?s:box);
                if(isFeed?sample.Own && sample.RowKey.BadgeX!=0:sample.ScoreX!=0 && (sample.Own || sample.Highlighted))
                {
                    found.Add(new AutoCalMatch{Id=id,Name=isFeed?"本人击杀栏":"得分提示",Pixels=box,Score=1,
                        Detail="仅为截图定位候选，框尺寸沿用当前设置。"});done=true;
                    if(isFeed)f=box;
                }
            }
        }
    }
    static Rectangle ProbeBox(Rectangle seed,int dx,int dy)
    {return new Rectangle(seed.X+dx,seed.Y+dy,seed.Width,seed.Height);}
    static AutoCalMatch FindMarker(Bitmap image,int mode,Rectangle seed)
    {
        var bounds=new Rectangle(Point.Empty,image.Size);
        int[] arms=new int[4];int mid,outside;double quality;
        using(var crop=new Bitmap(120,120,PixelFormat.Format24bppRgb))
        using(Graphics g=Graphics.FromImage(crop))
        {
            for(int radius=0;radius<=3;radius++)
            for(int j=-radius;j<=radius;j++)for(int i=-radius;i<=radius;i++)
            {
                if(Math.Max(Math.Abs(i),Math.Abs(j))!=radius)continue;
                Rectangle r=ProbeBox(seed,(int)Math.Round(i*image.Height/360.0),(int)Math.Round(j*image.Height/360.0));
                if(!bounds.Contains(r))continue;
                g.DrawImage(image,new Rectangle(0,0,120,120),r,GraphicsUnit.Pixel);
                bool color,mint;int profile;double body,head;
                int kind=ReticleGeometry.Classify(crop,out color,out profile,out body,out head);
                bool match=kind!=0 || HeadshotMarkerVision.Scan(crop,out mint) ||
                    MultiplayerVision.Marker(crop,40,30,arms,out mid) || (mode==1 && BattleVision.Marker(crop,arms,out outside,out mid,out quality));
                if(match)return new AutoCalMatch{Id="mark",Name="击杀红叉",Pixels=r,Score=kind==0?1:Math.Max(head,body),Detail="原图四臂形状匹配；保持当前框尺寸。"};
            }
        }
        return null;
    }
    static AutoCalMatch FindMedal(Bitmap image,Rectangle seed)
    {
        var detector=new MpMedalDetector();var bounds=new Rectangle(Point.Empty,image.Size);
        int stepX=Math.Max(4,(int)Math.Round(10*image.Height/1080.0)),stepY=Math.Max(5,(int)Math.Round(16*image.Height/1080.0));
        AutoCalMatch best=null;
        for(int radius=0;radius<=8;radius++)
        {
            for(int j=-radius;j<=radius;j++)for(int i=-radius;i<=radius;i++)
            {
                if(Math.Max(Math.Abs(i),Math.Abs(j))!=radius)continue;
                Rectangle area=ProbeBox(seed,i*stepX,j*stepY);if(!bounds.Contains(area))continue;
                MpMedalSample m=detector.Scan(image,area,image.Size);
                bool ordinary=m.Visible && m.Score>=.66 && m.Scale>=1.5;
                if(!ordinary && !(m.Title.Visible && m.RimFamily!=0))continue;
                double q=ordinary?m.Score:1;
                if(best==null || q>best.Score)best=new AutoCalMatch{Id="medal",Name="主勋章",Pixels=area,Score=q,Detail="原图勋章轮廓匹配；保存前可核对。"};
            }
            if(best!=null)return best;
        }
        return null;
    }


    static void FindCountdownOne(List<AutoCalMatch> matches,Bitmap image)
    {
        Rectangle bounds=new Rectangle(Point.Empty,image.Size);
        Rectangle search=Rectangle.FromLTRB(image.Width/3,image.Height/10,image.Width*2/3,image.Height/2);
        using(Bitmap crop=image.Clone(search,PixelFormat.Format24bppRgb))
        {
            Rectangle digit;double score;
            if(!new CountdownOneDetector().Find(crop,image.Size,search.Location,out digit,out score))return;
            digit.Offset(search.Location);
            Rectangle result=Rectangle.FromLTRB(digit.X-digit.Width*3,digit.Y-digit.Height*5/2,
                digit.Right+digit.Width*3,digit.Bottom+digit.Height/2);
            matches.Add(new AutoCalMatch{Id=CountdownOneDetector.RegionId,Name="开局倒计时",Pixels=Rectangle.Intersect(bounds,result),
                Score=score,Detail="已同时匹配部署倒数标题和数字 1。"});
        }
    }
    static byte[] Dilate(byte[] mask,int w,int h)
    {byte[] result=new byte[mask.Length];for(int y=0;y<h;y++)for(int x=0;x<w;x++){int at=y*w+x;if(mask[at]==0)continue;for(int dy=-1;dy<=1;dy++){int ny=y+dy;if(ny<0||ny>=h)continue;for(int dx=-1;dx<=1;dx++){int nx=x+dx;if(nx>=0&&nx<w)result[ny*w+nx]=1;}}}return result;}
    static int[] SampleOffsets(int[] points,int tw,int stride,int count)
    {int n=Math.Min(count,points.Length);int[] offsets=new int[n];for(int i=0;i<n;i++){int p=points[i*points.Length/n];offsets[i]=p/tw*stride+p%tw;}return offsets;}
    static double FindSoft(byte[] mask,byte[] near,int w,int h,BattlePattern pattern,Rectangle search,out int bx,out int by)
    {
        bx=by=0;if(pattern.Positive.Length<20||pattern.Negative.Length<12)return 0;
        int[] anchors=SampleOffsets(pattern.Positive,pattern.Width,w,16),positive=SampleOffsets(pattern.Positive,pattern.Width,w,128),negative=SampleOffsets(pattern.Negative,pattern.Width,w,96);
        int x0=Math.Max(0,search.Left),y0=Math.Max(0,search.Top),x1=Math.Min(w-pattern.Width,search.Right),y1=Math.Min(h-pattern.Height,search.Bottom);double best=0;
        for(int y=y0;y<=y1;y+=2)for(int x=x0;x<=x1;x+=2)
        {int origin=y*w+x,on=0,off=0;foreach(int p in anchors)if(near[origin+p]!=0)on++;if(on<anchors.Length*.80)continue;
         foreach(int p in negative)if(mask[origin+p]!=0)off++;if(off>negative.Length*.12)continue;on=0;foreach(int p in positive)if(near[origin+p]!=0)on++;
         double score=on/(double)positive.Length*(1-off/(double)negative.Length*.5);if(score>best){best=score;bx=x;by=y;}}
        if(best>.65){int cx=bx,cy=by;for(int y=Math.Max(y0,cy-2);y<=Math.Min(y1,cy+2);y++)for(int x=Math.Max(x0,cx-2);x<=Math.Min(x1,cx+2);x++){int origin=y*w+x,on=0,off=0;foreach(int p in positive)if(near[origin+p]!=0)on++;foreach(int p in negative)if(mask[origin+p]!=0)off++;if(off>negative.Length*.12)continue;double score=on/(double)positive.Length*(1-off/(double)negative.Length*.5);if(score>best){best=score;bx=x;by=y;}}}
        return best;
    }
    static void FindHudKnock(List<AutoCalMatch> matches,Bitmap image)
    {
        Rectangle bounds=new Rectangle(Point.Empty,image.Size);
        Rectangle search=Rectangle.FromLTRB(image.Width/3,image.Height/6,image.Width*3/5,image.Height*2/5);
        using(Bitmap crop=image.Clone(search,PixelFormat.Format24bppRgb))
        {
            HudKnockMatch match=new HudKnockDetector().Scan(crop,image.Size,search.Location);
            if(!match.Hit)return;
            Rectangle result=match.Location;
            result.Offset(search.Location);
            result.Inflate(Math.Max(10,(int)Math.Round(image.Width*.046)),Math.Max(12,result.Height/2));
            matches.Add(new AutoCalMatch{Id=HudKnockDetector.RegionId,Name="击倒提示",
                Pixels=Rectangle.Intersect(bounds,result),Score=Math.Min(1,match.Score),Detail="已匹配红底和小人形状。"});
        }
    }
    static void FindDeath(List<AutoCalMatch> found,Bitmap image,string root)
    {
        string path=TemplatePath(root,"阵亡回放模板","阵亡回放模板.png");if(!File.Exists(path))return;double best=0;Rectangle winner=Rectangle.Empty;
        using(Bitmap template=new Bitmap(path))
        {
            // Use the template's white text mask. Exterior background is not evidence.
            byte[] white=BattleVision.Mask(image,false);for(int k=0;k<white.Length;k++)white[k]=(byte)(white[k]&1);byte[] near=Dilate(white,image.Width,image.Height);
            for(int i=0;i<=20;i++){double scale=image.Height/1440.0*(.65+i*.05);BattlePattern pattern=BattleVision.Pattern(template,false,scale);int x,y;double score=FindSoft(white,near,image.Width,image.Height,pattern,new Rectangle(0,0,image.Width*3/4,image.Height/3),out x,out y);if(score>best){best=score;winner=new Rectangle(x,y,pattern.Width,pattern.Height);}}
        }
        if(best>=.92)found.Add(new AutoCalMatch{Id="death",Name="阵亡回放标题",Pixels=winner,Score=best,Detail="标题文字匹配；需要实际阵亡回放截图"});
    }
    static List<Rectangle> GoldComponents(Pixels p)
    {
        const int cell=4;int w=(p.W+cell-1)/cell,h=(p.H+cell-1)/cell;bool[] ink=new bool[w*h],seen=new bool[w*h];int[] stack=new int[w*h];
        for(int y=0;y<p.H;y++)for(int x=0;x<p.W;x++)if(p.Gold(x,y))ink[(y/cell)*w+x/cell]=true;
        // A weapon silhouette can split an otherwise continuous ring into two
        // components. Close small cell gaps before fitting the original pixels.
        bool[] joined=new bool[ink.Length];for(int yy=0;yy<h;yy++)for(int xx=0;xx<w;xx++)if(ink[yy*w+xx])for(int dy=-2;dy<=2;dy++)for(int dx=-2;dx<=2;dx++){int nx=xx+dx,ny=yy+dy;if(nx>=0&&ny>=0&&nx<w&&ny<h)joined[ny*w+nx]=true;}ink=joined;
        List<Rectangle> result=new List<Rectangle>();
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
        {int id=y*w+x;if(!ink[id]||seen[id])continue;int n=0,count=0,left=x,right=x,top=y,bottom=y;stack[n++]=id;seen[id]=true;
         while(n>0){int at=stack[--n],xx=at%w,yy=at/w;count++;left=Math.Min(left,xx);right=Math.Max(right,xx);top=Math.Min(top,yy);bottom=Math.Max(bottom,yy);for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++){int nx=xx+dx,ny=yy+dy;if(nx<0||ny<0||nx>=w||ny>=h)continue;int k=ny*w+nx;if(ink[k]&&!seen[k]){seen[k]=true;stack[n++]=k;}}}
         Rectangle r=Rectangle.FromLTRB(left*cell,top*cell,Math.Min(p.W,(right+1)*cell),Math.Min(p.H,(bottom+1)*cell));double size=(double)r.Width/r.Height;
         if(count>=10 && r.Width>=p.H*.025 && r.Height>=p.H*.025 && r.Width<=p.H*.22 && r.Height<=p.H*.22 && size>.65 && size<1.55)result.Add(r);
        }
        return result;
    }
    static double RingSupport(Pixels p,double cx,double cy,double radius)
    {int hit=0;for(int k=0;k<40;k++){double a=k*Math.PI/20;bool on=false;for(int d=-1;d<=1;d++){int x=(int)Math.Round(cx+Math.Cos(a)*(radius+d)),y=(int)Math.Round(cy+Math.Sin(a)*(radius+d));if(p.Gold(x,y)){on=true;break;}}if(on)hit++;}return hit/40.0;}
    static AutoCalMatch FindUltimate(Bitmap image,Pixels p,string root)
    {
        List<Rectangle> components=GoldComponents(p);AutoCalMatch best=null;
        List<Bitmap> templates=new List<Bitmap>();List<Pixels> references=new List<Pixels>();
        try
        {
            string dir=Path.Combine(root,"终极技能模板");if(!Directory.Exists(dir))return null;
            foreach(string folder in Directory.GetDirectories(dir))foreach(string name in new[]{"满格.png","空.png"}){string path=Path.Combine(folder,name);if(File.Exists(path))using(Bitmap loaded=new Bitmap(path))templates.Add(Copy24(loaded));}
            foreach(Bitmap template in templates)references.Add(new Pixels(template));
            foreach(Rectangle box in components)
            {
                double d=Math.Min(box.Width,box.Height);
                for(int oy=-4;oy<=4;oy++)for(int ox=-4;ox<=4;ox++)for(int ri=0;ri<=24;ri++)
                {
                    double cx=box.X+box.Width*.5+ox*d*.02,cy=box.Y+box.Height*.5+oy*d*.02,radius=d*(.30+ri*.01),support=RingSupport(p,cx,cy,radius);if(support<.75)continue;
                    for(int ti=0;ti<templates.Count;ti++)
                    {
                        Bitmap template=templates[ti];Pixels refp=references[ti];double refRadius=Math.Min(template.Width,template.Height)*.425;
                        double s=radius/refRadius;double score=StableInterior(refp,p,cx,cy,s);
                        if(score<.58)continue;double total=score*.75+support*.25;
                        if(best==null || total>best.Score)
                        {int w=(int)Math.Round(template.Width*s),h=(int)Math.Round(template.Height*s);Rectangle rect=new Rectangle((int)Math.Round(cx-w*.5),(int)Math.Round(cy-h*.5),w,h);if(!new Rectangle(0,0,p.W,p.H).Contains(rect))continue;best=new AutoCalMatch{Id="ult",Name="终极技能",Pixels=rect,Score=total,Detail="金色圆环与中心图案匹配；定位后仍需本机满格/空参考"};}
                    }
                }
            }
        }
        finally{foreach(Bitmap b in templates)b.Dispose();}
        return best;
    }
    static double StableInterior(Pixels reference,Pixels now,double cx,double cy,double scale)
    {
        int hit=0,n=0;for(int y=(int)(reference.H*.25);y<reference.H*.75;y+=2)for(int x=(int)(reference.W*.23);x<reference.W*.77;x+=2)
        for(int direction=0;direction<2;direction++)
        {bool vertical=direction==1;int x2=x+(vertical?0:2),y2=y+(vertical?2:0);double d=reference.Lum(x2,y2)-reference.Lum(x,y);if(Math.Abs(d)<42)continue;double a=now.Lum((int)Math.Round(cx+(x-reference.W*.5)*scale),(int)Math.Round(cy+(y-reference.H*.5)*scale)),b=now.Lum((int)Math.Round(cx+(x2-reference.W*.5)*scale),(int)Math.Round(cy+(y2-reference.H*.5)*scale));n++;if((b-a)*d>0 && Math.Abs(b-a)>=Math.Max(14,Math.Abs(d)*.2))hit++;}
        return n<12?0:hit/(double)n;
    }
}

sealed class AutoCalReview : Form
{
    readonly ListView items;readonly List<AutoCalMatch> matches;readonly PictureBox preview;readonly Bitmap source;
    public List<AutoCalMatch> Approved=new List<AutoCalMatch>();
    public AutoCalReview(Bitmap image,List<AutoCalMatch> candidates)
    {
        matches=candidates;source=(Bitmap)image.Clone();Text="核对自动定位结果";Size=new Size(Math.Min(1180,Screen.PrimaryScreen.WorkingArea.Width-24),Math.Min(740,Screen.PrimaryScreen.WorkingArea.Height-35));MinimumSize=new Size(900,580);StartPosition=FormStartPosition.CenterParent;Font=new Font("Microsoft YaHei UI",10);BackColor=Color.FromArgb(16,23,32);ForeColor=Color.White;
        Label intro=new Label{Dock=DockStyle.Top,Height=55,Text="勾选要套用的项目。未找到或未勾选的框保持原样；套用后还可手动微调，最后才保存。",Padding=new Padding(12)};Controls.Add(intro);
        Panel bottom=new Panel{Dock=DockStyle.Bottom,Height=60};Controls.Add(bottom);Button apply=new Button{Text="套用勾选的定位",Left=16,Top=12,Width=190,Height=34};bottom.Controls.Add(apply);Button cancel=new Button{Text="取消",Left=220,Top=12,Width=110,Height=34};bottom.Controls.Add(cancel);cancel.Click+=delegate{DialogResult=DialogResult.Cancel;Close();};CancelButton=cancel;
        preview=new PictureBox{Dock=DockStyle.Fill,SizeMode=PictureBoxSizeMode.Zoom,BackColor=Color.Black};Controls.Add(preview);
        items=new ListView{Dock=DockStyle.Left,Width=350,View=System.Windows.Forms.View.Details,CheckBoxes=true,FullRowSelect=true,HideSelection=false,BackColor=Color.FromArgb(25,36,48),ForeColor=Color.White};items.Columns.Add("项目",170);items.Columns.Add("匹配",60);items.Columns.Add("像素位置",110);Controls.Add(items);items.BringToFront();intro.BringToFront();bottom.BringToFront();
        foreach(AutoCalMatch m in matches){ListViewItem item=new ListViewItem(new[]{m.Name,(m.Score*100).ToString("0")+"%",m.Pixels.X+","+m.Pixels.Y}){Checked=m.Selected,Tag=m};items.Items.Add(item);}
        items.SelectedIndexChanged+=delegate{Render();};items.ItemChecked+=delegate{if(IsHandleCreated)BeginInvoke((MethodInvoker)delegate{Render();});};
        apply.Click+=delegate{foreach(ListViewItem item in items.Items)if(item.Checked)Approved.Add((AutoCalMatch)item.Tag);DialogResult=DialogResult.OK;Close();};Shown+=delegate{Render();};
        foreach(Control control in bottom.Controls){Button button=control as Button;if(button!=null){button.BackColor=Color.FromArgb(38,67,80);button.ForeColor=Color.White;button.FlatStyle=FlatStyle.Flat;}}
        intro.Dock=bottom.Dock=items.Dock=preview.Dock=DockStyle.None;
        Action layout=delegate{int w=ClientSize.Width,h=ClientSize.Height;intro.SetBounds(0,0,w,55);bottom.SetBounds(0,h-60,w,60);items.SetBounds(0,55,350,h-115);preview.SetBounds(350,55,w-350,h-115);};Resize+=delegate{layout();};layout();
    }
    void Render()
    {
        Bitmap display=(Bitmap)source.Clone();using(Graphics g=Graphics.FromImage(display))foreach(ListViewItem item in items.Items)
        {AutoCalMatch m=(AutoCalMatch)item.Tag;using(Pen pen=new Pen(item.Selected?Color.White:Color.Lime,item.Selected?4:2))g.DrawRectangle(pen,m.Pixels);using(Font f=new Font("Microsoft YaHei UI",Math.Max(11,source.Width/115f)))using(Brush bg=new SolidBrush(Color.FromArgb(210,0,0,0)))using(Brush fg=new SolidBrush(Color.Lime)){SizeF size=g.MeasureString(m.Name,f);int y=Math.Max(0,m.Pixels.Top-(int)size.Height);g.FillRectangle(bg,m.Pixels.Left,y,size.Width,size.Height);g.DrawString(m.Name,f,fg,m.Pixels.Left,y);}}
        Image old=preview.Image;preview.Image=display;if(old!=null)old.Dispose();
    }
    protected override void Dispose(bool disposing){if(disposing){source.Dispose();if(preview.Image!=null)preview.Image.Dispose();}base.Dispose(disposing);}
}
static class AutoCalDefaults
{
    public static List<CalRegion> Load(string root,int mode)
    {
        Dictionary<string,string> cfg=new Dictionary<string,string>();string path=Path.Combine(root,"config.ini");if(File.Exists(path))foreach(string raw in File.ReadAllLines(path,Encoding.UTF8)){string line=raw.Split('#')[0].Trim();int eq=line.IndexOf('=');if(eq>0)cfg[line.Substring(0,eq).Trim()]=line.Substring(eq+1).Trim();}
        Func<string,int,int> get=delegate(string key,int fallback){int n;string v;return cfg.TryGetValue(key,out v)&&int.TryParse(v,out n)?n:fallback;};
        List<CalRegion> result=new List<CalRegion>();CalibrationProfile existing=File.Exists(Path.Combine(root,"本机校准.ini"))?CalibrationProfile.Parse(File.ReadAllText(Path.Combine(root,"本机校准.ini"),Encoding.UTF8)):new CalibrationProfile();
        int rw=get("战场参考宽",2560),rh=get("战场参考高",1440);
        Action<string,string,string,int,int,int,int,Color> add=delegate(string id,string name,string hint,int x,int y,int w,int h,Color color)
        {RectangleF value=new RectangleF(x/(float)rw,y/(float)rh,w/(float)rw,h/(float)rh),saved;if(!CalibrationProfile.Valid(value))throw new InvalidDataException(name+"原配置超出范围，请先在MOD中检查坐标");RectangleF def=value;if(existing.TryGet(mode,id,out saved))value=saved;result.Add(new CalRegion{Id=id,Name=name,Hint=hint,Rect=value,Default=def,Color=color});};
        int mw=get("标记框宽",120),mh=get("标记框高",120);add("mark","击杀红叉","仅在出现完整击杀红叉的截图中自动定位；其他时候可直接画框。",rw/2+get("标记X偏移",0)-mw/2,rh/2+get("标记Y偏移",0)-mh/2,mw,mh,Color.Cyan);
        int rows=mode==1?get("战场行数",2):get("行数",3);rows=Math.Max(1,Math.Min(3,rows));
        int feedWidth=get(mode==1?"战场左区宽":"左区宽",503);if(mode==0 && get("满列换行检测",0)==1)feedWidth=Math.Max(feedWidth,get("受害区X",340)+get("受害区宽",300)-get("左区X",42));
        if(mode==0)for(int i=0;i<rows;i++)add("feed"+i,(mode==1?"击倒栏":"备用击杀栏")+" · 第"+(i+1)+"行","需要完整的一行消息。未显示的行保留原位置，可直接画框。",get(mode==1?"战场左区X":"左区X",42),get((mode==1?"战场行":"行")+(i+1)+"Y",364+i*34)-(mode==1?6:0),feedWidth,get(mode==1?"战场行高":"行高",32)+(mode==1?14:0),Color.Gold);
        if(mode==1){RectangleF knock=HudKnockDetector.DefaultRegion;
            add(HudKnockDetector.RegionId,"击倒提示","使用出现红底小人的截图。",
                (int)Math.Round(knock.X*rw),(int)Math.Round(knock.Y*rh),(int)Math.Round(knock.Width*rw),(int)Math.Round(knock.Height*rh),Color.Red);
            add("armor","破甲图标","使用破甲提示实际出现的截图。",get("图标X",1300),get("图标Y",691),get("图标宽",275),get("图标高",260),Color.Orange);RectangleF reference=CountdownOneDetector.DefaultRegion;
            add(CountdownOneDetector.RegionId,"开局倒计时","使用同时显示「部署倒数」标题和「1」的截图。",
                (int)Math.Round(reference.X*rw),(int)Math.Round(reference.Y*rh),(int)Math.Round(reference.Width*rw),(int)Math.Round(reference.Height*rh),Color.Magenta);}
        else{
            foreach(string id in new[]{"medal","hudfeed","hudscore"})
            {
                RectangleF area=id=="medal"?MpMedalDetector.DefaultRegion:id=="hudfeed"?KillSoundApp.MpHudFeedRegion:KillSoundApp.MpHudScoreRegion;
                Rectangle def=CalibrationProfile.Map(area,new Rectangle(0,0,rw,rh));
                add(id,id=="medal"?"主勋章":id=="hudfeed"?"本人击杀栏":"得分提示","与游戏采样框一致。",def.X,def.Y,def.Width,def.Height,Color.MediumPurple);
            }
            add("ult","终极技能","需要亮金色满格图标；定位后按本机画面重新采集满格/空参考。",get("终极技能_框X",2418),get("终极技能_框Y",1132),get("终极技能_框宽",100),get("终极技能_框高",96),Color.MediumSpringGreen);add("death","阵亡回放标题","需要出现阵亡回放标题的截图。",get("阵亡回放X",36),get("阵亡回放Y",40),get("阵亡回放宽",360),get("阵亡回放高",110),Color.LightSkyBlue);}
        return result;
    }
    public static void Save(string root,int mode,List<CalRegion> regions,Dictionary<string,RectangleF> initial)
    {
        if(System.Diagnostics.Process.GetProcessesByName("击杀音效助手").Length>0 ||
            System.Diagnostics.Process.GetProcessesByName(StartupRegistration.HostProcessName).Length>0)throw new InvalidOperationException("请先从托盘退出MOD，再点保存。助手重启后读取新坐标；此工具不会结束它的进程。");
        string error=CalibrationEditor.Validate(regions);if(error!=null)throw new InvalidDataException(error);string file=Path.Combine(root,"本机校准.ini");CalibrationProfile profile=File.Exists(file)?CalibrationProfile.Parse(File.ReadAllText(file,Encoding.UTF8)):new CalibrationProfile();Dictionary<string,RectangleF> values=profile.Copy();
        foreach(CalRegion r in regions)if(r.Rect!=initial[r.Id]){RectangleF current;if(!profile.TryGet(mode,r.Id,out current))current=r.Default;if(current!=initial[r.Id])throw new InvalidOperationException("此框已被另一个窗口修改，请重新打开截图后再保存。");if(r.Rect==r.Default)values.Remove(mode+"."+r.Id);else values[mode+"."+r.Id]=r.Rect;}
        var legacy=profile.ClientKeys();foreach(CalRegion r in regions)if(r.Rect!=initial[r.Id])legacy.Remove(mode+"."+r.Id);
        CalibrationProfile.SaveAtomic(file,new CalibrationProfile(values,legacy));
    }
}
static class ImageCalibratorTool
{
    [DllImport("user32.dll")]static extern bool SetProcessDPIAware();
    public static void Run(string[] args)
    {
        CalibrationDpi.Initialize();Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ImageCalibratorHome());
    }
}
sealed class ImageCalibratorHome : Form
{
    readonly TextBox folder;readonly ComboBox mode;readonly Label state;
    public ImageCalibratorHome()
    {
        Text="CODM 图片定位助手";ClientSize=new Size(740,310);MinimumSize=Size;StartPosition=FormStartPosition.CenterScreen;Font=new Font("Microsoft YaHei UI",11);BackColor=Color.FromArgb(16,23,32);ForeColor=Color.White;
        Controls.Add(new Label{Text="导入完整游戏截图，定位后核对，再保存到MOD。",Left=24,Top=22,Width=680,Height=30});
        folder=new TextBox{Left=24,Top=66,Width=540,Text=AppDomain.CurrentDomain.BaseDirectory,ForeColor=Color.Black,BackColor=Color.White};Controls.Add(folder);Button choose=new Button{Text="MOD文件夹…",Left=576,Top=62,Width=140,Height=34};Controls.Add(choose);choose.Click+=delegate{using(FolderBrowserDialog d=new FolderBrowserDialog{Description="选择包含config.ini和终极技能模板的MOD文件夹"})if(d.ShowDialog(this)==DialogResult.OK)folder.Text=d.SelectedPath;};
        mode=new ComboBox{Left=24,Top=117,Width=220,DropDownStyle=ComboBoxStyle.DropDownList,ForeColor=Color.Black,BackColor=Color.White};mode.Items.AddRange(new object[]{"多人模式","使命战场"});mode.SelectedIndex=0;Controls.Add(mode);
        Button start=new Button{Text="打开截图并自动定位",Left=263,Top=112,Width=300,Height=42};Controls.Add(start);start.Click+=delegate{Start();};
        state=new Label{Text="截图应包含完整游戏画面。只定位实际可见的提示；未找到的项目保持原样。\n支持不同分辨率及画面比例；窗口标题栏、桌面或黑边可在下一步裁掉。\n终极技能换框后仍需重新标定满格/空参考。",Left=24,Top=180,Width=690,Height=100,ForeColor=Color.Silver};Controls.Add(state);
        foreach(Control control in Controls){Button button=control as Button;if(button!=null){button.BackColor=Color.FromArgb(38,67,80);button.ForeColor=Color.White;button.FlatStyle=FlatStyle.Flat;}}
    }
    void Start()
    {
        try
        {
            string root=Path.GetFullPath(folder.Text.Trim());if(!File.Exists(Path.Combine(root,"config.ini")))throw new FileNotFoundException("所选文件夹没有config.ini，请选择MOD所在文件夹。");
            string source=Path.Combine(root,"击杀音效助手.cs");if(!File.Exists(Path.Combine(root,"击杀音效助手.exe"))||!File.Exists(source)||!File.ReadAllText(source,Encoding.UTF8).Contains("Rectangle CalResolve("))throw new InvalidOperationException("此MOD版本不支持本机校准坐标，请先使用带可视化校准的v1。旧版不能只靠写文件实现换位。");
            using(OpenFileDialog d=new OpenFileDialog{Filter="完整游戏截图|*.png;*.jpg;*.jpeg;*.bmp",Title="选择朋友的完整游戏截图"})
            {
                if(d.ShowDialog(this)!=DialogResult.OK)return;int selected=mode.SelectedIndex;List<CalRegion> regions=AutoCalDefaults.Load(root,selected);Dictionary<string,RectangleF> initial=new Dictionary<string,RectangleF>();foreach(CalRegion r in regions)initial[r.Id]=r.Rect;
                using(CalibrationEditor editor=new CalibrationEditor(selected,regions,new Size(1920,1080)))
                {editor.ConfigureStandalone(root);editor.LoadScreenshot(d.FileName);editor.SaveRequested=delegate{AutoCalDefaults.Save(root,selected,regions,initial);};editor.Shown+=delegate{editor.BeginInvoke((MethodInvoker)delegate{editor.StartAutoLocate();});};if(editor.ShowDialog(this)==DialogResult.OK)state.Text="已保存到："+Path.Combine(root,"本机校准.ini")+"\n原文件已备份为.ini.bak。重新启动MOD后生效。\n终极技能框变更后，请在自己的电脑上重标满格/空参考。";}
            }
        }
        catch(Exception e){MessageBox.Show(this,e.Message,"未完成定位",MessageBoxButtons.OK,MessageBoxIcon.Information);}
    }
}

// Multiplayer kill audio: a mutually exclusive per-life five-stage bank.
sealed class MpKillCue
{
    public string Path, Label;
    public int Volume, Stage;
}
partial class KillSoundApp
{
    int mpKillSoundMode; // 0 = original single sound; 1 = progressive, capped at five.
    int mpProgressCount;
    readonly string[] mpProgressSounds = { "", "", "", "", "" };
    readonly int[] mpProgressVolumes = { 100, 100, 100, 100, 100 };
    readonly TextBox[] mpProgressBoxes = new TextBox[5];
    readonly NumericUpDown[] mpProgressVolumeBoxes = new NumericUpDown[5];
    readonly List<Control> mpNormalControls = new List<Control>();
    GroupBox mpProgressGroup;
    RadioButton mpSingleRadio, mpProgressRadio;
    Label mpProgressStatus;
    Button mpProgressReset;

    void BuildMpKillAudioUi(ref int y, int width)
    {
        GroupBox normal = MkGroup(pnlMP, "② 多人 · 击杀 / 连杀共用音效", 14, y, width, 190);y += 206;
        normal.Name = "gSound";
        mpSingleRadio = new RadioButton { Text = "普通音效（每杀同一个）" };
        mpProgressRadio = new RadioButton { Text = "进阶音效（一至五杀）" };
        mpSingleRadio.SetBounds(24, 28, 300, 28);mpProgressRadio.SetBounds(350, 28, 300, 28);
        normal.Controls.Add(mpSingleRadio);normal.Controls.Add(mpProgressRadio);
        mpSingleRadio.CheckedChanged += delegate { if(calibReady && !soundBoxSyncing && mpSingleRadio.Checked)SetMpKillSoundMode(0); };
        mpProgressRadio.CheckedChanged += delegate { if(calibReady && !soundBoxSyncing && mpProgressRadio.Checked)SetMpKillSoundMode(1); };
        Label file = new Label { Text = "普通音效：" };file.SetBounds(24, 72, 92, 26);normal.Controls.Add(file);
        txtKill = new TextBox();txtKill.SetBounds(124, 70, 876, 28);normal.Controls.Add(txtKill);
        Button browse = MkBtn2("浏览…", 1010, 69, 90, 30, delegate { BrowseInto(txtKill,"mpkill"); });normal.Controls.Add(browse);
        Button preview = MkBtn2("试听", 1108, 69, 80, 30, delegate { PlaySoundFile(txtKill.Text.Trim(),"试听·击杀音效",mpKillVol); });normal.Controls.Add(preview);
        Label volume = new Label { Text = "普通音量：" };volume.SetBounds(24,116,92,26);normal.Controls.Add(volume);
        sldKill = MkSlider(normal,124,112,456,mpKillVol);
        lblVolKill = new Label();lblVolKill.SetBounds(592,116,90,26);normal.Controls.Add(lblVolKill);
        sldKill.ValueChanged += delegate { if(calibReady && !soundBoxSyncing){mpKillVol=sldKill.Value;lblVolKill.Text=mpKillVol+"%";OnVolumeChanged("mpkill");} };
        foreach(Control c in new Control[]{file,txtKill,browse,preview,volume,sldKill,lblVolKill})mpNormalControls.Add(c);
        Label hint = new Label { Text = "普通：每杀播放同一音效；进阶：按本条命的一至五杀播放。连杀音乐可单独启用。" };
        hint.SetBounds(24,158,1400,26);normal.Controls.Add(hint);
        mpProgressGroup = MkGroup(pnlMP,"一至五杀进阶音效",14,y,width,384);y+=400;
        mpProgressGroup.Name = "gMpProgressive";
        for(int i=0;i<5;i++)
        {
            int slot=i,top=30+i*44;
            Label label = new Label { Text = (i+1)+"杀音效：" };label.SetBounds(24,top+2,92,26);mpProgressGroup.Controls.Add(label);
            TextBox box = new TextBox();box.SetBounds(124,top,700,28);mpProgressBoxes[i]=box;mpProgressGroup.Controls.Add(box);
            string kind = "mpprogress"+i;
            mpProgressGroup.Controls.Add(MkBtn2("浏览…",836,top-1,90,30,delegate { BrowseInto(mpProgressBoxes[slot],"mpprogress"+slot); }));
            mpProgressGroup.Controls.Add(MkBtn2("试听",938,top-1,80,30,delegate { PreviewMpProgress(slot); }));
            Label volLabel = new Label { Text = "音量 %：" };volLabel.SetBounds(1032,top+2,86,26);mpProgressGroup.Controls.Add(volLabel);
            NumericUpDown vol = new NumericUpDown { Minimum=0, Maximum=100, Value=100 };vol.SetBounds(1124,top,70,28);
            mpProgressVolumeBoxes[i]=vol;mpProgressGroup.Controls.Add(vol);
            vol.ValueChanged += delegate { if(!calibReady || soundBoxSyncing)return; lock(mpStateLock)mpProgressVolumes[slot]=(int)mpProgressVolumeBoxes[slot].Value;WriteConfig();UpdateMpProgressStatus(); };
            HookSoundBox(box,kind);
        }
        mpProgressStatus = new Label();mpProgressStatus.SetBounds(24,260,1400,28);mpProgressGroup.Controls.Add(mpProgressStatus);
        mpProgressReset = MkBtn2("重置进阶计数",24,300,180,32,delegate { ManualResetMpProgress("界面按钮"); });mpProgressGroup.Controls.Add(mpProgressReset);
        Label resetHint = new Label { Text = "局内快捷键：Ctrl+Alt+R；重置后下一杀从第一档开始。" };resetHint.SetBounds(230,302,1000,28);mpProgressGroup.Controls.Add(resetHint);
        Label rule = new Label { Text = "每次有效击杀进一档，第五杀起一直播放第五档；死亡清零，无时间限制。试听不计数，未设置的档位静音。建议用 WAV 保持低延迟。" };
        rule.SetBounds(24,344,1400,30);mpProgressGroup.Controls.Add(rule);
    }

    void SetMpKillSoundMode(int value)
    {
        value=value==1?1:0;
        lock(mpStateLock)
        {
            if(mpKillSoundMode==value)return;
            mpKillSoundMode=value;mpProgressCount=0;
            CancelMpKillPlayback();
        }
        WriteConfig();SyncMpProgressUi();UpdateSoundTitle();
        Log("[多人击杀音效] 已选择"+(value==1?"一至五杀进阶":"普通单音效")+"，另一种不参与实战播放；进阶计数清零。");
    }

    void SyncMpProgressUi()
    {
        if(mpSingleRadio==null)return;
        bool wasSyncing=soundBoxSyncing;soundBoxSyncing=true;
        try
        {
            mpSingleRadio.Checked=mpKillSoundMode==0;mpProgressRadio.Checked=mpKillSoundMode==1;
            foreach(Control c in mpNormalControls){c.Enabled=mpKillSoundMode==0;c.Visible=mpKillSoundMode==0;}
            for(int i=0;i<5;i++){mpProgressBoxes[i].Text=mpProgressSounds[i];mpProgressVolumeBoxes[i].Value=mpProgressVolumes[i];}
            mpProgressGroup.Enabled=mpKillSoundMode==1;
            mpProgressGroup.Visible=mpKillSoundMode==1;
            UpdateMpProgressStatus();
            if(appearanceReady)LayoutModernAppearance();
        }
        finally{soundBoxSyncing=wasSyncing;}
    }

    void UpdateMpProgressStatus()
    {
        if(mpProgressStatus==null)return;
        int count;lock(mpStateLock)count=mpProgressCount;
        int missing=0;for(int i=0;i<5;i++)if(string.IsNullOrWhiteSpace(mpProgressSounds[i]))missing++;
        mpProgressStatus.Text=mpKillSoundMode==0?"当前使用普通音效；五档设置已保留。":"本条命："+(count==5?"5 杀及以上":count+" 杀")+"  ·  下一杀：第 "+Math.Min(5,count+1)+" 档"+(missing>0?"  ·  尚有 "+missing+" 档未设置":"");
    }

    void ResetMpProgressCount(string why, bool report)
    {
        lock(mpStateLock)mpProgressCount=0;
        if(report)Log("[多人进阶] 计数清零（"+why+"），下一杀播放第一档。");
    }

    void ManualResetMpProgress(string from)
    {
        if(gameMode!=0 || mpKillSoundMode!=1)return;
        lock(mpStateLock){mpProgressCount=0;CancelMpKillPlayback();}
        Log("[多人进阶] 手动清零（"+from+"），下一杀播放第一档；连杀 BGM 计数不变。");
        UpdateMpProgressStatus();
    }

    // The existing marker/feed pair gate must pass BEFORE this selection is called.
    MpKillCue SelectAcceptedKillCue(bool multi, bool headshot=false)
    {
        lock(mpStateLock)
        {
            int stage=0;
            if(gameMode==0 && mpKillSoundMode==1)
            {
                if(enabled)mpProgressCount=Math.Min(5,mpProgressCount+1);
                stage=Math.Max(1,mpProgressCount);
            }
            if(gameMode==0 && headshot)
                return new MpKillCue { Path=mpHeadshotSound,Volume=mpHeadshotVolume,Stage=stage,Label="爆头击杀音效" };
            if(stage>0)
                return new MpKillCue { Path=mpProgressSounds[stage-1],Volume=mpProgressVolumes[stage-1],Stage=stage,Label="击杀音效·进阶第"+stage+"档" };
            return new MpKillCue { Path=multi && !string.IsNullOrEmpty(multiSound)?multiSound:killSound,Volume=multi?multiVol:killVol,Label=multi?"连杀音效":"击杀音效" };
        }
    }

    MpKillCue PlayAcceptedKillCue(bool multi, bool headshot=false)
    {
        lock(mpStateLock)
        {
            MpKillCue cue=SelectAcceptedKillCue(multi,headshot);
            PlaySoundFile(cue.Path,cue.Label,cue.Volume);
            if(cue.Stage>0)Log("[多人进阶] 第"+cue.Stage+"档 · "+cue.Label+" → "+ShowPath(cue.Path));
            return cue;
        }
    }

    bool IsConfiguredMpKillSound(string path,int volume)
    {
        if(volume==mpHeadshotVolume && string.Equals(path,mpHeadshotSound,StringComparison.OrdinalIgnoreCase))return true;
        if(mpKillSoundMode==0)return string.Equals(path,mpKillSound,StringComparison.OrdinalIgnoreCase) && volume==mpKillVol;
        for(int i=0;i<5;i++)if(volume==mpProgressVolumes[i] && string.Equals(path,mpProgressSounds[i],StringComparison.OrdinalIgnoreCase))return true;
        return false;
    }

    void CancelMpKillPlayback()
    {
        CancelMpKillAudio();
        // Invalidate queued MP3 fallback as well, without stopping BGM or skill audio.
        System.Threading.Interlocked.Increment(ref eventAudioGeneration);
        wpfSfxCheckAt=0;
        OnUi(delegate
        {
            try{if(wpfSfx!=null){wpfSfx.Stop();wpfSfx.Close();wpfSfx=null;}}catch{}
            try{PlaySound(null,IntPtr.Zero,0);}catch{}
            for(int i=mciAliases.Count-1;i>=0;i--){try{mciSendString("stop "+mciAliases[i],null,0,IntPtr.Zero);mciSendString("close "+mciAliases[i],null,0,IntPtr.Zero);}catch{}}
            mciAliases.Clear();mciTimes.Clear();
        });
    }

    void PreviewMpProgress(int slot)
    {
        if(slot<0 || slot>=5)return;
        ApplyMpProgressSoundChange("mpprogress"+slot);
        PlaySoundFile(mpProgressSounds[slot],"试听·击杀音效第"+(slot+1)+"档",mpProgressVolumes[slot]);
    }

    bool ApplyMpProgressSoundChange(string kind)
    {
        if(kind==null || !kind.StartsWith("mpprogress",StringComparison.Ordinal))return false;
        if(soundBoxSyncing || !calibReady)return true;
        int slot;if(!int.TryParse(kind.Substring(10),out slot) || slot<0 || slot>=5)return true;
        string path=mpProgressBoxes[slot].Text.Trim();
        lock(mpStateLock){if(path==mpProgressSounds[slot])return true;mpProgressSounds[slot]=path;}
        WriteConfig();UpdateMpProgressStatus();
        Log("[多人进阶] 第"+(slot+1)+"档音效="+ShowPath(path));return true;
    }

    void CommitMpProgressBoxes()
    {
        for(int i=0;i<5;i++)if(mpProgressBoxes[i]!=null)mpProgressSounds[i]=mpProgressBoxes[i].Text.Trim();
    }

    string MpProgressSignature()
    {
        StringBuilder b=new StringBuilder();b.Append(mpKillSoundMode).Append('|');
        for(int i=0;i<5;i++)b.Append(mpProgressSounds[i]).Append('|').Append(mpProgressVolumes[i]).Append('\n');
        return b.ToString();
    }

    bool ReadMpProgressSetting(string key,string value)
    {
        if(key=="多人击杀音效模式"){mpKillSoundMode=value=="进阶" || value=="1"?1:0;return true;}
        for(int i=0;i<5;i++)
        {
            string prefix="多人进阶"+(i+1);
            if(key==prefix+"音效"){mpProgressSounds[i]=value;return true;}
            if(key==prefix+"音量"){int v;if(int.TryParse(value,out v))mpProgressVolumes[i]=Math.Max(0,Math.Min(100,v));return true;}
        }
        return false;
    }

    void WriteMpProgressSettings(StringBuilder b)
    {
        b.AppendLine("# 多人音效互斥选择：普通 / 进阶。进阶按每条命累计，五杀封顶，死亡或 Ctrl+Alt+R 清零。");
        b.AppendLine("多人击杀音效模式="+(mpKillSoundMode==1?"进阶":"普通"));
        for(int i=0;i<5;i++){b.AppendLine("多人进阶"+(i+1)+"音效="+mpProgressSounds[i]);b.AppendLine("多人进阶"+(i+1)+"音量="+mpProgressVolumes[i]);}
    }
}

partial class KillSoundApp
{
    string brHeadshotSound;
    int brHeadshotVolume=-1;
    TextBox brHeadshotBox;
    NumericUpDown brHeadshotVolumeBox;

    string mpHeadshotSound="";
    int mpHeadshotVolume=100;
    TextBox mpHeadshotBox;
    NumericUpDown mpHeadshotVolumeBox;

    void BuildBattleHeadshotUi(ref int y,int width)
    {
        var group=MkGroup(pnlBR,"战场 · 爆头击杀音效",14,y,width,152);
        group.Name="gBrHeadshotSound";
        y+=168;
        var fileLabel=new Label {Text="爆头音效"};
        fileLabel.SetBounds(24,38,90,26);
        group.Controls.Add(fileLabel);
        brHeadshotBox=new TextBox();
        brHeadshotBox.SetBounds(124,36,620,28);
        group.Controls.Add(brHeadshotBox);
        HookSoundBox(brHeadshotBox,"brheadshot");
        group.Controls.Add(MkBtn2("浏览…",756,35,90,30,delegate { BrowseInto(brHeadshotBox,"brheadshot"); }));
        group.Controls.Add(MkBtn2("试听",858,35,80,30,delegate
        {
            ApplySoundChange("brheadshot");
            PlaySoundFile(brHeadshotSound,"战场爆头击杀试听",brHeadshotVolume);
        }));
        var volumeLabel=new Label {Text="音量（%）"};
        volumeLabel.SetBounds(24,84,90,26);
        group.Controls.Add(volumeLabel);
        brHeadshotVolumeBox=new NumericUpDown {Minimum=0,Maximum=100,Value=brHeadshotVolume};
        brHeadshotVolumeBox.SetBounds(124,81,82,28);
        group.Controls.Add(brHeadshotVolumeBox);
        brHeadshotVolumeBox.ValueChanged+=delegate
        {
            if(!calibReady || soundBoxSyncing)return;
            brHeadshotVolume=(int)brHeadshotVolumeBox.Value;
            WriteConfig();
        };
    }

    void BuildMpHeadshotUi(ref int y,int width)
    {
        var group=MkGroup(pnlMP,"多人 · 爆头击杀音效",14,y,width,152);
        group.Name="gMpHeadshotSound";
        y+=168;
        var fileLabel=new Label {Text="爆头音效"};
        fileLabel.SetBounds(24,38,90,26);
        group.Controls.Add(fileLabel);
        mpHeadshotBox=new TextBox();
        mpHeadshotBox.SetBounds(124,36,620,28);
        group.Controls.Add(mpHeadshotBox);
        HookSoundBox(mpHeadshotBox,"mpheadshot");
        group.Controls.Add(MkBtn2("浏览…",756,35,90,30,delegate { BrowseInto(mpHeadshotBox,"mpheadshot"); }));
        group.Controls.Add(MkBtn2("试听",858,35,80,30,delegate
        {
            ApplySoundChange("mpheadshot");
            PlaySoundFile(mpHeadshotSound,"试听·爆头击杀音效",mpHeadshotVolume);
        }));
        var volumeLabel=new Label {Text="音量（%）"};
        volumeLabel.SetBounds(24,84,90,26);
        group.Controls.Add(volumeLabel);
        mpHeadshotVolumeBox=new NumericUpDown {Minimum=0,Maximum=100,Value=mpHeadshotVolume};
        mpHeadshotVolumeBox.SetBounds(124,81,82,28);
        group.Controls.Add(mpHeadshotVolumeBox);
        mpHeadshotVolumeBox.ValueChanged+=delegate
        {
            if(!calibReady || soundBoxSyncing)return;
            lock(mpStateLock)mpHeadshotVolume=(int)mpHeadshotVolumeBox.Value;
            WriteConfig();
        };
        var hint=new Label {Text="准星出现爆头红叉时，只播放爆头音效。进阶模式下，爆头计入本条命的击杀数。"};
        hint.SetBounds(226,84,920,28);
        group.Controls.Add(hint);
    }

    bool mpMedalEnabled, syncingMpMedal;
    string mpMedalSound="";
    int mpMedalVolume=70;
    CheckBox mpMedalCheck;
    TextBox mpMedalFile;
    NumericUpDown mpMedalVolumeBox;
    volatile ArmorAudio mpMedalAudio;
    readonly MpMedalDetector mpMedalDetector=new MpMedalDetector();
    readonly MpMedalLatch mpMedalLatch=new MpMedalLatch();
    Rectangle mpMedalRect,mpMedalViewport;
    Bitmap mpMedalBuf;
    Graphics mpMedalG;
    bool mpMedalRequested,mpMedalShared;
    int mpMedalScanAt,mpMedalGrabAt,mpMedalWarningAt,mpMedalCount;

    void BuildMpMedalUi(ref int y,int width)
    {
        var group=MkGroup(pnlMP,"多人 · 勋章音效",14,y,width,147);
        y+=157;
        var check=new CheckBox {Text="启用勋章音效"};
        check.SetBounds(24,35,180,26);group.Controls.Add(check);mpMedalCheck=check;
        check.CheckedChanged+=delegate
        {
            if(!calibReady || syncingMpMedal)return;
            lock(mpStateLock)
            {
                mpMedalEnabled=check.Checked;mpMedalLatch.Reset();
                if(!mpMedalEnabled && mpMedalAudio!=null)mpMedalAudio.Cancel();
            }
            WriteConfig();
        };
        mpMedalFile=new TextBox {ReadOnly=true};
        mpMedalFile.SetBounds(210,33,560,28);group.Controls.Add(mpMedalFile);
        group.Controls.Add(MkBtn2("选择音效…",782,31,110,32,delegate { PickMpMedalSound(); }));
        group.Controls.Add(MkBtn2("试听",904,31,72,32,delegate { PreviewMpMedalSound(); }));
        var volume=new Label {Text="音量（%）"};
        volume.SetBounds(24,85,96,24);group.Controls.Add(volume);
        mpMedalVolumeBox=new NumericUpDown {Minimum=0,Maximum=ArmorAudio.MaxLiveVolume,Value=mpMedalVolume};
        mpMedalVolumeBox.SetBounds(122,82,86,28);group.Controls.Add(mpMedalVolumeBox);
        mpMedalVolumeBox.ValueChanged+=delegate
        {
            if(!calibReady || syncingMpMedal)return;
            lock(mpStateLock)
            {
                mpMedalVolume=(int)mpMedalVolumeBox.Value;
                if(mpMedalVolume==0 && mpMedalAudio!=null)mpMedalAudio.Cancel();
            }
            WriteConfig();
        };
        var hint=new Label {Text="主勋章弹出时播放 WAV。100% 为原音量，最高 200%。"};
        hint.SetBounds(226,85,595,25);group.Controls.Add(hint);
    }

    void SyncMpMedalUi()
    {
        if(mpMedalCheck==null)return;
        syncingMpMedal=true;
        try
        {
            mpMedalCheck.Checked=mpMedalEnabled;
            mpMedalFile.Text=mpMedalSound;
            mpMedalVolumeBox.Value=mpMedalVolume;
        }
        finally{syncingMpMedal=false;}
    }

    void PickMpMedalSound()
    {
        using(var dialog=new OpenFileDialog {Title="选择多人勋章音效",Filter="WAV 音频 (*.wav)|*.wav"})
        {
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            lock(mpStateLock)
            {
                mpMedalSound=dialog.FileName;mpMedalLatch.Reset();
                if(mpMedalAudio!=null)mpMedalAudio.Cancel();
            }
            SyncMpMedalUi();
            WriteConfig();
        }
    }

    void PreviewMpMedalSound()
    {
        if(!mpMedalSound.EndsWith(".wav",StringComparison.OrdinalIgnoreCase) || !File.Exists(mpMedalSound)){ShowToast("请先选择可用的 WAV 勋章音效。");return;}
        if(mpMedalVolume==0){ShowToast("勋章音量当前为 0%。");return;}
        WarmMpMedalSound(true);
        if(!TryPlayMpMedalSound())ShowToast("音效正在预载，请稍后再试听。");
    }

    bool TryPlayMpMedalSound()
    {
        ArmorAudio player=mpMedalAudio;
        int volume=mpMedalVolume;
        return volume>0 && player!=null && player.TryPlay(mpMedalSound,volume);
    }

    void WarmMpMedalSound(bool preview=false)
    {
        if((!mpMedalEnabled && !preview) || !mpMedalSound.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))return;
        if(mpMedalAudio==null)
            mpMedalAudio=new ArmorAudio(line=>Log(line.Replace("破甲音频","勋章音频")),volumeAtPlayback:true);
        mpMedalAudio.Update(mpMedalSound,mpMedalVolume);
    }

    Rectangle DefaultMedalRect(){return CalibrationProfile.Map(MpMedalDetector.DefaultRegion,CalBounds(0));}
    Rectangle CalMedalRect(){return CalResolve(0,MpMedalDetector.RegionId,DefaultMedalRect());}

    void ScheduleMpMedalCapture(int now)
    {
        mpMedalRequested=mpMedalShared=false;
        if(!mpMedalEnabled || !soundEnabled || mpMedalVolume<=0 || String.IsNullOrEmpty(mpMedalSound))return;
        if(mpMedalScanAt!=0 && unchecked(now-mpMedalScanAt)<16)return;
        mpMedalViewport=CalBounds(0);
        mpMedalRect=CalMedalRect();
        if(mpMedalRect.Width<48 || mpMedalRect.Height<40 || !mpMedalViewport.Contains(mpMedalRect))return;
        mpMedalRequested=true;
        mpMedalScanAt=now;
    }

    Rectangle IncludeMpMedalCapture(Rectangle original)
    {
        if(!mpMedalRequested)return original;
        Rectangle expanded=Rectangle.Union(original,mpMedalRect);
        return (long)expanded.Width*expanded.Height<=500000?expanded:original;
    }

    void ScanMpMedal(int now)
    {
        if(!mpMedalRequested)return;
        try
        {
            Bitmap image=mergeBuf;
            Rectangle crop;
            if(mpMedalShared)
                crop=new Rectangle(mpMedalRect.X-mergeRect.X,mpMedalRect.Y-mergeRect.Y,mpMedalRect.Width,mpMedalRect.Height);
            else
            {
                // Large unions fall back to a local grab after red-cross playback for the current frame.
                if(mpMedalGrabAt!=0 && unchecked(now-mpMedalGrabAt)<(capSlowMode?40:30))return;
                mpMedalGrabAt=now;
                image=GetBuf(ref mpMedalBuf,ref mpMedalG,mpMedalRect.X,mpMedalRect.Y,mpMedalRect.Width,mpMedalRect.Height);
                crop=new Rectangle(Point.Empty,image.Size);
            }
            var sample=mpMedalDetector.Scan(image,crop,mpMedalViewport.Size);
            if(!mpMedalLatch.Observe(sample,now) || !MultiplayerAllowed())return;
            bool submit=TryPlayMpMedalSound();
            mpMedalCount++;
            Log("[多人勋章] #"+mpMedalCount+" 主勋章弹出，来源="+mpMedalLatch.LastRoute+" 轮廓="+sample.Score.ToString("F2")+
                " 比例="+sample.Scale.ToString("F2")+" 神话外框="+sample.RimFamily+" 轮廓点="+sample.RimScore+" 标题点="+sample.Title.StrokeCount+" 金/紫边缘点="+sample.Title.BrightContrast+"/"+sample.Title.VioletContrast+" "+(submit?"已提交独立音频":"音频未就绪"));
        }
        catch(Exception ex)
        {
            if(unchecked(now-mpMedalWarningAt)>5000)
            {mpMedalWarningAt=now;Log("[多人勋章] 本轮未能识别："+ex.Message);}
        }
    }
}


struct MpMedalSample
{
    public double Score,Scale;
    public int RimScore,RimFamily,RimScale;
    public MythicTitleSample Title;
    public bool Visible {get{return Score>0;}}
}

sealed class MpMedalDetector
{
    readonly MythicMedalRim rim=new MythicMedalRim();
    public const string RegionId="medal";
    public static readonly RectangleF DefaultRegion=new RectangleF(810f/1920,66f/1080,300f/1920,260f/1080);
    // Contrast taps on the outer rim only. Each consecutive eight pairs cover one part of the outline.
    static readonly byte[] Outline=Convert.FromBase64String("bCZwKWYmaildJ10sTipOL1cnVy1lIGEjWiJWJVIkTid8JnwsdCR0KowrjC+FKoEtgyOHJnkhfSSJJI0ncB90Ikg4TThMSExCSjFONEI6PTpHTkJOO1E7VTQtNDEyRTdFkTSMNJc7nDuSRY9Bqy2rMpNTl1aiLqYxlkmWT5E6jDpUdlFyWXlZf151XnpPc095XnxegkpwSnZZcll3bX5weoJ4hXSHdYpxfHV8en17gHdye3KAd3h6dHOBdn14fnh5");
    sealed class Pattern
    {
        public readonly int[] Light,Dark;
        public readonly double Scale;
        public readonly Rectangle Centers;
        public Pattern(Rectangle crop,int stride,double pixelX,double pixelY,double scale)
        {
            Scale=scale;
            Light=new int[Outline.Length/4];Dark=new int[Light.Length];
            int minX=0,maxX=0,minY=0,maxY=0;
            Func<int,int,int> at=(x,y)=>{
                int dx=(int)Math.Round((x-110)*pixelX*scale);
                int dy=(int)Math.Round((y-80)*pixelY*scale);
                minX=Math.Min(minX,dx);maxX=Math.Max(maxX,dx);
                minY=Math.Min(minY,dy);maxY=Math.Max(maxY,dy);
                return dy*stride+dx*3;
            };
            for(int i=0;i<Light.Length;i++)
            {
                int o=i*4;
                Light[i]=at(Outline[o],Outline[o+1]);Dark[i]=at(Outline[o+2],Outline[o+3]);
            }
            Centers=Rectangle.FromLTRB(-minX,-minY,crop.Width-maxX,crop.Height-maxY);
        }
    }

    Size frameSize,viewportSize;
    int frameStride;
    Pattern[] patterns;
    void Configure(Rectangle crop,Size viewport,int stride)
    {
        if(crop.Size==frameSize && viewportSize==viewport && stride==frameStride)return;
        frameSize=crop.Size;viewportSize=viewport;frameStride=stride;
        double y=viewport.Height/1080.0,x=viewport.Width/1920.0;
        var all=new List<Pattern>();
        for(int i=7;i<37;i++)all.Add(new Pattern(crop,stride,y,y,.94+i*.035));
        if(Math.Abs(x-y)>.10*y)
            for(int i=7;i<37;i++)all.Add(new Pattern(crop,stride,x,y,.94+i*.035));
        patterns=all.ToArray();
    }

    static unsafe int Luma(byte* p)
    {return (29*p[0]+150*p[1]+77*p[2]+128)>>8;}

    static unsafe double Measure(byte* center,Pattern pattern)
    {
        int total=0,min=8,strength=0;
        for(int g=0;g<pattern.Light.Length;g+=8)
        {
            int count=0;
            for(int i=g;i<g+8;i++)
            {
                int difference=Luma(center+pattern.Light[i])-Luma(center+pattern.Dark[i]);
                if(difference>=16)count++;
                if(difference>0)strength+=Math.Min(difference,96);
            }
            if(count<3)return 0;
            total+=count;min=Math.Min(min,count);
            if(total+pattern.Light.Length-g-8<32)return 0;
        }
        double score=.75*total/48+.15*min/8+.10*strength/(48*96);
        return score>=.60?score:0;
    }

    public unsafe MpMedalSample Scan(Bitmap frame,Rectangle crop,Size viewport)
    {
        var result=new MpMedalSample();
        if(!new Rectangle(Point.Empty,frame.Size).Contains(crop))return result;
        BitmapData data=frame.LockBits(crop,ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            Configure(crop,viewport,data.Stride);
            byte* start=(byte*)data.Scan0;
            double scale=viewport.Height/1080.0;
            int x=crop.Width/2,y=crop.Height/2;
            double best=0;
            foreach(Pattern pattern in patterns)
            {
                for(int oy=-10;oy<=10;oy+=2)
                    for(int ox=-6;ox<=6;ox+=2)
                    {
                        int px=x+(int)Math.Round(ox*scale),py=y+(int)Math.Round(oy*scale);
                        if(!pattern.Centers.Contains(px,py))continue;
                        double score=Measure(start+py*data.Stride+px*3,pattern);
                        if(score<=best)continue;
                        best=score;result.Scale=pattern.Scale;
                    }
            }
            result.Score=best;
            rim.Scan(start,data.Stride,crop.Size,viewport,ref result);
            result.Title=MythicMedalTitle.Measure(start,data.Stride,crop.Size,viewport);
            return result;
        }
        finally{frame.UnlockBits(data);}
    }
}


// Neutral outlined caption at the position where a medal title parks.
// No OCR: brightness + low saturation + a nearby dark edge describe
// the glyph fill, and coarse distribution makes a thin bright line fail.
internal struct MythicTitleSample
{
    public int StrokeCount, StrokeSpan, WarmGlyphCount;
    public int BrightGold, BrightContrast, GoldBalance, Violet, VioletContrast, VioletBalance;
    public bool LowResolution;
    public bool HasGlyph
    {
        get
        {
            return WarmGlyphCount>=60 &&
                ((BrightGold>=100 && BrightContrast>=24 && GoldBalance>=10) ||
                 (Violet>=300 && VioletContrast>=100 && VioletBalance>=80));
        }
    }
    public bool Visible { get {return StrokeCount>=(LowResolution?280:315) && StrokeSpan>=8 && HasGlyph;} }
}

internal static unsafe class MythicMedalTitle
{
    static int P(int i, double scale) {return (int)Math.Round(i*scale);}
    static int Luma(byte* p) {return (19*p[2]+38*p[1]+7*p[0])>>6;}

    // LockBits points at top-left of the medal crop. Coordinates center on the
    // calibrated frame; nominal crop is (810,66)+(300,260) at 1920x1080.
    public static MythicTitleSample Measure(byte* scan, int stride, Size crop, Size viewport)
    {
        var sample=new MythicTitleSample();
        sample.LowResolution=viewport.Height<900;
        double scale=viewport.Height/1080.0;
        if(scale<=0)return sample;
        int cx=crop.Width/2,cy=crop.Height/2;
        int offset=P(2,scale);
        if(offset<1)offset=1;
        if(cx+P(-48,scale)-offset<0 || cx+P(47,scale)+offset>=crop.Width ||
           cy+P(84,scale)-offset<0 || cy+P(107,scale)+offset>=crop.Height)return sample;
        byte* ink=stackalloc byte[96*24];
        for(int y=0;y<24;y++)
        {
            byte* row=scan+(cy+P(84+y,scale))*stride;
            for(int x=0;x<96;x++)
            {
                byte* p=row+(cx+P(x-48,scale))*3;
                int l=Luma(p);
                bool match=false;
                if(l>=160 && p[2]-p[0]<62 && p[1]-p[0]<50)
                {
                    int d=Math.Min(Math.Min(Luma(p-offset*stride),Luma(p+offset*stride)),
                                   Math.Min(Luma(p-offset*3),Luma(p+offset*3)));
                    match=d<120 && l-d>=58;
                }
                ink[y*96+x]=(byte)(match?1:0);
            }
        }
        int bestAt=0,bestSum=0;
        for(int top=0;top<=6;top++)
        {
            int total=0;
            for(int i=top*96;i<(top+18)*96;i++)total+=ink[i];
            if(total>bestSum){bestSum=total;bestAt=top;}
        }
        if(bestSum<130)return sample;
        int span=0;
        for(int column=0;column<16;column++)
        {
            int count=0;
            for(int y=bestAt;y<bestAt+18;y++)
                for(int x=column*6;x<column*6+6;x++)count+=ink[y*96+x];
            if(count>=4)span++;
        }
        sample.StrokeCount=bestSum;
        sample.StrokeSpan=span;
        if(bestSum>=275 && span>=8 &&
           cx+P(-63,scale)>=0 && cx+P(62,scale)<crop.Width &&
           cy+P(-43,scale)>=0 && cy+P(59,scale)<crop.Height)
        {
            // A map sign can satisfy the caption and loose warm-color tests.
            // An emblem has contrasting gold highlights or violet contours on
            // both sides of the center, inside a tighter box above the caption.
            int dist=2*offset;
            bool glyphInBounds=cx+P(-43,scale)-dist>=0 && cx+P(43,scale)+dist<crop.Width &&
                cy+P(-40,scale)-dist>=0 && cy+P(42,scale)+dist<crop.Height;
            int goldLeft=0,goldRight=0,violetLeft=0,violetRight=0;
            for(int y=-43;y<60;y++)
            {
                byte* row=scan+(cy+P(y,scale))*stride;
                for(int x=-63;x<63;x++)
                {
                    byte* p=row+(cx+P(x,scale))*3;
                    if(p[2]>=193 && p[2]-p[1]>=7 && p[1]-p[0]>=19)sample.WarmGlyphCount++;
                    if(glyphInBounds && x>=-43 && x<=43 && y>=-40 && y<=42)
                    {
                        if(p[2]>=225 && p[1]>=175 && p[1]-p[0]>=22)
                        {
                            sample.BrightGold++;
                            if(x<-4)goldLeft++;
                            if(x>4)goldRight++;
                            int d=Math.Min(Math.Min(Luma(p-dist*stride),Luma(p+dist*stride)),
                                           Math.Min(Luma(p-dist*3),Luma(p+dist*3)));
                            if(Luma(p)-d>=56)sample.BrightContrast++;
                        }
                        if(p[0]>=100 && p[0]-p[1]>=45 && p[2]-p[1]>=17)
                        {
                            sample.Violet++;
                            if(x<-4)violetLeft++;
                            if(x>4)violetRight++;
                            int d=Math.Max(Math.Max(Luma(p-dist*stride),Luma(p+dist*stride)),
                                           Math.Max(Luma(p-dist*3),Luma(p+dist*3)));
                            if(d-Luma(p)>=40)sample.VioletContrast++;
                        }
                    }
                }
            }
            sample.GoldBalance=Math.Min(goldLeft,goldRight);
            sample.VioletBalance=Math.Min(violetLeft,violetRight);
        }
        return sample;
    }
}


// Four sectors around each skin's initial flash, leaving the title and reward glyph out.
// Tap positions are in half-resolution pixels relative to the calibrated medal center.
sealed unsafe class MythicMedalRim
{
    static readonly byte[][] Rims={
        Convert.FromBase64String("3+ff6wAo4vHi7QAd1enZ6QAa3O3c6QAW3/nj+QMO5Pfg9wEN6ufm5wAS4PXk9QMKIOcg4wAhD+sT6wAWKugm6AAUI+8j6wASH/cb9wMOGvEc7wASFPIU7gARFt0a3QAP4BDgFAAc+R/5IwAU6hbmFgAV4iDiJAAS9R71IgAM7x7rHgAK5hHmDQMK5RXjFwAKGw0fDQAXHwUfCQATCSEJJQARFhQaFAAQBSEFHQMLHREdFQAMFRsVHQALHwsbCwMK"),
        Convert.FromBase64String("2ebd5gA41+zb7AA37vXq9QA22P7c/gMh9eP13wMh4OPg5wAw9uv27wMg6Obo6gAwF+YX6gA2IeIh5gA2EPQU9AAzIOcg4wEjCuMK3wMjDesN7wMhKOwk7AAxHNwc2AMh3AjgCAMy3QzhDAMt4AjcCAEo2gHeAQMi5BfoFwAw4QzdDAEe5hvqGwAq7CPwIwAmIggeCAM1HggiCAEnGxUZEwAyIgweDAMfGRkVGQAvJQIhAgMgGB0UHQAlIQAh/AAj"),
        Convert.FromBase64String("/N/64QA43/Pj8wA42+bf5gA43evh6wA4/uT65AAr3u/i7wAr1enZ6QMV6OPo5wAXAuEG4QA4I+cf5wAsIe0d7QAgBNwG3gAeFNoU3gAbCt8K4wAaJuQi5AAXFvcW8wASACL8IgA45wbnCgAn8iTyIAMS3gniCQAb5RHpEQMS7BbsEgMR4Q3lDQAV+iP4IQAW/yIDIgA4BSEDHwAVCyAHIAAUEhkSFQARDRsJGwAPECEOHwMKIgUeBQMLDCUMIQMK"),
        Convert.FromBase64String("6fjt+AMQ8+Xz6QMS5vTi9AER8uny5QER7fjp+AEO+uL65gMP7ejv6gMO6+/r8wMMFfgV9AAZCugK7AMMFfAR8AMMG/Yb+gMKHQAf/gANJP0m/wALD+kP7QMKKfol+gMK4wPhBQAo9h72GgMU9hr2HgEP8h7yGgMO/CD8HAMN/Bz8IAEN3wvjCwMN8hryHgELFA8UCwEXDB4MGgMTFhoWHgERBCEEHQMRHgcgCQAXFQsVDwAWBR0FIQEQHBcYFwMQ"),
        Convert.FromBase64String("9u3y7QAX3fbh9gML8uHw4wAR+Of44wAO+OH84QAQ3vzi/AMK7tnu3QAM8try3AAMIuQi6AAdHuUe6QAYDucO4wAZCecL5QASHfwd+AAQHfgh+AEKBtkG3QAPDvAS8AAO+Bf4GwAX9Bb0GgAW+iX6IQAR9CT0IAAP8RDxFAIM5wbjBgAQ8BXwGQAM7BToFAEKEBIQFgAiHwAbAAMQAx0FHwAWDBMMFwAWFQoVDgAVGwcbCwAVEQ4REgINCRYJGgAR"),
        Convert.FromBase64String("6/Lr7gA46uzm7AA47u7u6gA44Pvg9wA1/Of65QAy7Pns9QAs9PDy7gAo9On25wAmFfYV8gA4EuoU6gAnIv0i+QAmD+0R6wAiA+YH5gAdG/of+gAWB+gL6AAUE/AX8AAS9BPwEwAp8hnyGwAj7xDrEAAe5wbnCgAZ4QvjCQAX+Rr5HgAV5w7pDAMN9h72GgMMDRoNHAArDxEREwAkGAsYDwAbCh4KGgMSAiICHgMPBh8GGwMOIQkhDQAOIwMnAwAL"),
        Convert.FromBase64String("3+ff6wAo2end6QAi2OTc5AMV7eXr5wAd3+vj6wMS5uTm5gAa4OLg3gER2/zf/AAYHugi6AEcIuke6QMaFuMW5wAjJ+Qj5AMSH/kf/QAWEuUQ5wAYIO8g6wAXJu4m8gAY5wflCQAl4wLhAAAf2wzfDAAc2QfdBwAY1gLaAgAV3RDhEAAR6B3qGwAP7BfoFwASFx0VGwAcBCMIIwAbIRIhDgAaHxwdGgATAx4HHgAUEyMTJwELJgciBwALJwMn/wAN")
    };
    static readonly int[] Minimum={27,25,27,22,25,29,25};
    static readonly int[] RedTaps={16,21,84,-14,-15,80,-20,-9,69,21,22,67,-16,-20,66,20,17,63,-12,-22,62,-4,-18,62,18,-10,58,8,24,58,-10,-13,57,11,18,57,-5,-23,56,5,-20,56,15,-16,56,-12,23,56,7,-14,55,4,27,53,-16,-25,53,0,-25,53,-23,-13,52,-6,22,52,-14,-10,52,-18,19,51};
    sealed class Pattern
    {
        public readonly int Family, Scale;
        public readonly bool Fits;
        public readonly int[] A=new int[32],B=new int[32];
        public Pattern(byte[] rim,int family,int size,Size crop,int stride,int dx,int dy,double scaleX,double scaleY)
        {
            Family=family;Scale=size;
            int x=crop.Width/2,y=crop.Height/2;
            for(int i=0;i<32;i++)
            {
                int n=i*6;
                int ax=x+(int)Math.Round(2*(Math.Round((sbyte)rim[n]*size/100.0)+dx)*scaleX);
                int ay=y+(int)Math.Round(2*(Math.Round((sbyte)rim[n+1]*size/100.0)+dy)*scaleY);
                int bx=x+(int)Math.Round(2*(Math.Round((sbyte)rim[n+2]*size/100.0)+dx)*scaleX);
                int by=y+(int)Math.Round(2*(Math.Round((sbyte)rim[n+3]*size/100.0)+dy)*scaleY);
                if(ax<0 || ax+1>=crop.Width || bx<0 || bx+1>=crop.Width ||
                   ay<0 || ay+1>=crop.Height || by<0 || by+1>=crop.Height)return;
                A[i]=ay*stride+ax*3;B[i]=by*stride+bx*3;
            }
            Fits=true;
        }
    }
    Size cachedCrop,cachedView;
    int cachedStride;
    Pattern[][] patterns;
    int[][] redOffsets;
    int lastFamily;

    void Configure(Size crop,Size view,int stride)
    {
        if(cachedCrop==crop && cachedView==view && cachedStride==stride)return;
        cachedCrop=crop;cachedView=view;cachedStride=stride;
        patterns=null;
        double scaleX=view.Width/1920.0,scaleY=view.Height/1080.0;
        if(Math.Abs(scaleX-scaleY)<.1*scaleY)scaleX=scaleY;
        if(scaleX<=0 || scaleY<=0 || crop.Width<Math.Ceiling(110*scaleX)+3 || crop.Height<Math.Ceiling(120*scaleY)+3)return;
        int x=crop.Width/2,y=crop.Height/2;
        int[,] offsets={{0,0},{-1,0},{1,0},{0,-1},{0,1}};
        redOffsets=new int[offsets.GetLength(0)][];
        for(int oi=0;oi<redOffsets.Length;oi++)
        {
            var row=redOffsets[oi]=new int[RedTaps.Length/3];
            for(int i=0;i<row.Length;i++)
            {
                int n=i*3;
                int px=x+(int)Math.Round(2*(RedTaps[n]+offsets[oi,0])*scaleX);
                int py=y+(int)Math.Round(2*(RedTaps[n+1]+offsets[oi,1])*scaleY);
                if(px<0 || px+1>=crop.Width || py<0 || py+1>=crop.Height){redOffsets[oi]=null;break;}
                row[i]=py*stride+px*3;
            }
        }
        patterns=new Pattern[Rims.Length][];
        for(int i=0;i<Rims.Length;i++)
        {
            var p=new List<Pattern>();
            foreach(int s in new[]{100,95,105,90,110,115,120,125,130,135,140,145})
            {
                for(int oi=0;oi<offsets.GetLength(0);oi++)
                {
                    Pattern pattern=new Pattern(Rims[i],i,s,crop,stride,offsets[oi,0],offsets[oi,1],scaleX,scaleY);
                    if(pattern.Fits)p.Add(pattern);
                }
            }
            patterns[i]=p.ToArray();
        }
    }

    static int Component(byte* a,int stride,int c)
    {
        byte* b=a+stride;
        int r=(a[2]+a[5]+b[2]+b[5]+2)>>2,g=(a[1]+a[4]+b[1]+b[4]+2)>>2,bl=(a[0]+a[3]+b[0]+b[3]+2)>>2;
        if(c==0)return (r+2*g+bl)>>2;
        if(c==1)return r-g;
        if(c==2)return g-bl;
        return bl-r;
    }

    bool RedFlash(byte* frame,int stride)
    {
        foreach(int[] row in redOffsets)
        {
            if(row==null)continue;
            int count=0;
            for(int i=0;i<row.Length;i++)
            {
                byte* p=frame+row[i];byte* b=p+stride;
                int r=p[2]+p[5]+b[2]+b[5],g=p[1]+p[4]+b[1]+b[4],bl=p[0]+p[3]+b[0]+b[3];
                if(r-Math.Max(g,bl)>=4*RedTaps[3*i+2] && ++count>=16)return true;
                if(count+row.Length-1-i<16)break;
            }
        }
        return false;
    }

    static int Score(byte* frame,Pattern p,int stride,int need)
    {
        byte[] rim=Rims[p.Family];int score=0;
        for(int sector=0;sector<4;sector++)
        {
            int good=0;
            for(int j=0;j<8;j++)
            {
                int i=sector*8+j,n=i*6,c=rim[n+4];
                if(Component(frame+p.A[i],stride,c)-Component(frame+p.B[i],stride,c)>=rim[n+5])good++;
                if(good+7-j<4 || score+good+31-i<need)return 0;
            }
            score+=good;
        }
        return score;
    }

    public void Scan(byte* frame,int stride,Size crop,Size view,ref MpMedalSample sample)
    {
        Configure(crop,view,stride);
        if(patterns==null)return;
        for(int q=0;q<patterns.Length;q++)
        {
            int family=(lastFamily+q)%patterns.Length;
            if(family==3 && !RedFlash(frame,stride))continue;
            int minimum=Minimum[family];
            foreach(Pattern p in patterns[family])
            {
                int score=Score(frame,p,stride,Math.Max(minimum,sample.RimScore+1));
                if(score>=minimum && score>sample.RimScore)
                {
                    sample.RimScore=score;sample.RimFamily=family+1;sample.RimScale=p.Scale;
                    lastFamily=family;return;
                }
            }
        }
    }
}

sealed class MpMedalLatch
{
    bool initialized, hasFire, hasOrdinary, hasFlash, locked, hasCaption, hadQuietCaption;
    int captionOn, captionOff, lastAt, lastFireAt, lastOrdinaryAt, lastFlashAt, quietCaptionAt;
    public string LastRoute { get; private set; }

    public void Reset()
    {
        initialized=hasFire=hasOrdinary=hasFlash=locked=hasCaption=hadQuietCaption=false;
        captionOn=captionOff=0;
        LastRoute=null;
    }

    public bool Observe(MpMedalSample sample,int now)
    {
        bool retained=sample.Title.StrokeCount>=(sample.Title.LowResolution?150:180) && sample.Title.StrokeSpan>=7;
        bool baseline=!initialized || unchecked(now-lastAt)>160;
        if(baseline)
        {
            Reset(); initialized=true;
            locked=retained || sample.RimFamily>0;
            hasCaption=retained;
        }
        lastAt=now;
        bool caption=sample.Title.Visible;
        if(retained)captionOff=0;
        else {captionOff=Math.Min(3,captionOff+1);hadQuietCaption=true;quietCaptionAt=now;}
        captionOn=caption?Math.Min(2,captionOn+1):0;

        // Loose matches on small, stationary skin art don't count as the
        // regular shield's enlarged animation. Preserve its quick path.
        bool ordinary=sample.Visible && sample.Scale>=1.50 && (sample.Score>=.66 || sample.Scale>=1.80);
        bool plainStart=ordinary && (!hasOrdinary || unchecked(now-lastOrdinaryAt)>=140);
        if(ordinary){hasOrdinary=true;lastOrdinaryAt=now;}
        bool flash=sample.RimFamily!=0 && (!sample.Title.LowResolution || sample.RimScale>90);
        bool flashStart=flash && (!hasFlash || unchecked(now-lastFlashAt)>=230);
        if(flash){hasFlash=true;lastFlashAt=now;}

        int fromFire=hasFire?unchecked(now-lastFireAt):int.MaxValue;
        if(locked && captionOff>=2 && (hasCaption || fromFire>=330))
        {
            locked=false;hasCaption=false;
        }
        if(locked && caption)hasCaption=true;

        // The fallback uses the shared caption + center glyph layout. It can
        // recognize a new style even when there is no matching skin profile.
        bool recentCaptionGap=hadQuietCaption && unchecked(now-quietCaptionAt)<=90;
        bool fastSkin=flashStart && fromFire>=230 && (recentCaptionGap || (!hasCaption && fromFire>=400));
        // Reduced rendering resolution may leave only one clean title sample
        // before the next medal. Accept one especially strong, wide title.
        bool clearSmallTitle=sample.Title.LowResolution && sample.Title.StrokeCount>=430 &&
            sample.Title.StrokeSpan>=13 && sample.Title.HasGlyph && recentCaptionGap;
        if(baseline || (!fastSkin && (fromFire<245 || (!plainStart && (locked || (captionOn<2 && !clearSmallTitle))))))return false;
        LastRoute=fastSkin?"神话外框":plainStart?"普通外框":"标题+中央徽记";
        hasFire=locked=true;hasCaption=caption && !fastSkin;lastFireAt=now;
        return true;
    }
}

// An immutable clip bank shares the original render stream and its loader thread.
// All disk reads/decoding stay in LoadLoop; TryPlayBank only selects ready samples.
sealed partial class ArmorAudio
{
    sealed class BankRequest { public string[] Paths;public int[] Volumes; }
    volatile BankRequest bankRequested;
    volatile Clip[] bankPrepared;
    readonly Dictionary<string,string> bankErrors=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    int bankRate,bankChannels;

    public void UpdateBank(string[] paths,int[] volumes)
    {
        if(paths==null || volumes==null || paths.Length!=volumes.Length)throw new ArgumentException("Audio bank");
        BankRequest old=bankRequested;bool same=old!=null && old.Paths.Length==paths.Length;
        if(same)for(int i=0;i<paths.Length;i++)if(old.Paths[i]!=paths[i] || old.Volumes[i]!=volumes[i]){same=false;break;}
        if(same)return;
        requested=null;prepared=null;
        bankRequested=new BankRequest{Paths=(string[])paths.Clone(),Volumes=(int[])volumes.Clone()};
        changed.Set();
    }

    void LoadBank()
    {
        BankRequest req=bankRequested;if(!ready || req==null)return;
        string current=DefaultOutputId();
        if(!string.Equals(current,activeOutputId,StringComparison.Ordinal))
        {ready=false;prepared=null;bankPrepared=null;reopen=true;log("[多人击杀音频] 默认输出设备变化，正在重新预开。");return;}
        int rate=sampleRate,ch=channels;
        Clip[] previous=bankRate==rate && bankChannels==ch?bankPrepared:null;
        List<Clip> clips=new List<Clip>();
        for(int i=0;i<req.Paths.Length;i++)
        {
            string path=req.Paths[i];int volume=req.Volumes[i];
            if(string.IsNullOrEmpty(path) || !path.EndsWith(".wav",StringComparison.OrdinalIgnoreCase))continue;
            string stamp="missing";
            try
            {
                FileInfo f=new FileInfo(path);if(!f.Exists)continue;
                stamp=f.Length+"|"+f.LastWriteTimeUtc.Ticks;Clip cached=null;
                if(previous!=null)foreach(Clip c in previous)if(c.Path==path && c.Volume==volume && c.Stamp==stamp){cached=c;break;}
                if(cached==null)
                {
                    string failed;if(bankErrors.TryGetValue(path,out failed) && failed==stamp+"|"+rate+"|"+ch+"|"+volume)continue;
                    cached=new Clip{Path=path,Volume=volume,Stamp=stamp,Samples=Decode(File.ReadAllBytes(path),rate,ch,volume)};
                    bankErrors.Remove(path);log("[多人击杀音频] 已预载 "+path+"；触发不读磁盘。");
                }
                clips.Add(cached);
            }
            catch(Exception ex){bankErrors[path]=stamp+"|"+rate+"|"+ch+"|"+volume;log("[多人击杀音频] 预载失败 "+path+"："+ex.Message);}
        }
        if(object.ReferenceEquals(req,bankRequested) && ready && rate==sampleRate && ch==channels)
        {bankRate=rate;bankChannels=ch;bankPrepared=clips.ToArray();}
    }

    bool TryPlayBank(string path,int volume)
    {
        BankRequest req=bankRequested;Clip[] clips=bankPrepared;
        if(!ready || req==null || clips==null || bankRate!=sampleRate || bankChannels!=channels)return false;
        bool configured=false;
        for(int i=0;i<req.Paths.Length;i++)if(req.Volumes[i]==volume && string.Equals(path,req.Paths[i],StringComparison.OrdinalIgnoreCase)){configured=true;break;}
        if(!configured)return false;
        foreach(Clip c in clips)
        {
            if(c.Volume!=volume || !string.Equals(path,c.Path,StringComparison.OrdinalIgnoreCase))continue;
            Cue cue=new Cue{Audio=c,CancelVersion=cancelVersion,At=System.Diagnostics.Stopwatch.GetTimestamp()};
            System.Threading.Interlocked.Exchange(ref pending,cue);return true;
        }
        return false;
    }
}


#endif
