// Midjourney Proxy - Proxy for Midjourney's Discord, enabling AI drawings via API with one-click face swap. A free, non-profit drawing API project.
// Copyright (C) 2024 trueai.org

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

// Additional Terms:
// This software shall not be used for any illegal activities.
// Users must comply with all applicable laws and regulations,
// particularly those related to image and video processing.
// The use of this software for any form of illegal face swapping,
// invasion of privacy, or any other unlawful purposes is strictly prohibited.
// Violation of these terms may result in termination of the license and may subject the violator to legal action.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using CSRedis;
using Midjourney.License;
using Newtonsoft.Json.Linq;
using Serilog;

namespace Midjourney.Services
{
    /// <summary>
    /// Discord 实例服务，负责处理 Discord 相关的任务管理和执行
    /// </summary>
    public class DiscordService : IDiscordService, IAccountRuntimeKeyProvider
    {
        /// <summary>
        /// 全局正在运行的任务列表
        /// </summary>
        public static readonly ConcurrentDictionary<string, TaskInfo> GlobalRunningTasks = new();

        /// <summary>
        /// 工作线程处理 URL 垫图的单次抓取超时（其他准备阶段 URL 统一使用 ImaginePrepareLimits.UrlFetchTimeout）
        /// </summary>
        private static readonly TimeSpan ImagineUrlFetchTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// 悠船单任务触发 relax 异常使用自动重试时允许尝试的最大账号数（含首次提交账号）。
        /// </summary>
        private const int YouChuanRelaxRetryMaxAccounts = 3;

        /// <summary>
        /// 后台任务执行器 — 替代所有 Task.Run fire-and-forget
        /// </summary>
        private readonly BackgroundTaskExecutor _backgroundExecutor;

        private readonly object _accountLock = new();

        private readonly ILogger _logger = Log.Logger;

        private readonly INotifyService _notifyService;
        private readonly IFreeSql _freeSql = FreeSqlHelper.FreeSql;

        /// <summary>
        /// 当前实例正在运行的任务列表
        /// key: TaskInfo.Id, value: TaskInfo
        /// </summary>
        private readonly ConcurrentDictionary<string, TaskInfo> _runningTasks = [];

        private readonly Task _longTask;
        private readonly CancellationTokenSource _longToken;

        private readonly HttpClient _httpClient;
        private readonly Dictionary<string, string> _paramsMap;

        private readonly string _discordInteractionUrl;
        private readonly string _discordAttachmentUrl;
        private readonly string _discordMessageUrl;

        private DiscordAccount _account;

        private readonly IYmTaskService _ymTaskService;

        private readonly IHttpClientFactory _httpClientFactory;

        /// <summary>
        /// 账号服务，用于悠船上游拒绝（relax 异常使用）时选择其他可用悠船账号自动重试。
        /// 通过构造参数注入；为 null 时不启用自动重试。
        /// </summary>
        private readonly DiscordAccountService _accountService;

        /// <summary>
        /// Relax 队列
        /// </summary>
        private readonly RedisQueue<TaskInfoQueue> _relaxQueue;

        /// <summary>
        /// 默认或快速队列
        /// </summary>
        private readonly RedisQueue<TaskInfoQueue> _defaultOrFastQueue;

        /// <summary>
        /// 放大专属队列（不限制并发）
        /// </summary>
        private readonly RedisQueue<TaskInfoQueue> _upscaleQueue;

        /// <summary>
        /// 图生文专属队列 = 默认队列数
        /// </summary>
        private readonly RedisQueue<TaskInfoQueue> _describeQueue;

        /// <summary>
        /// 图生文专属并发 = 默认并发数
        /// </summary>
        private readonly RedisConcurrent _describeConcurrent;

        /// <summary>
        /// Relax 并发控制
        /// </summary>
        private readonly RedisConcurrent _relaxConcurrent;

        /// <summary>
        /// 默认或快速并发控制
        /// </summary>
        private readonly RedisConcurrent _defaultOrFastConcurrent;

        /// <summary>
        /// redis 执行信号锁, 收到到通知后立即执行
        /// </summary>
        private readonly object _redisJobLock = new();

        /// <summary>
        /// redis 执行信号量
        /// </summary>
        private readonly SemaphoreSlim _redisJobSignal = new(0, 1);

        /// <summary>
        /// 种子获取任务锁，单节点单账号最大并行任务不超过，默认 12
        /// </summary>
        private readonly AsyncParallelLock _seekParallelLock = new(12);

        public DiscordService(
            DiscordAccount account,
            INotifyService notifyService,
            Dictionary<string, string> paramsMap,
            IHttpClientFactory httpClientFactory,
            BackgroundTaskExecutor backgroundExecutor,
            DiscordAccountService accountService = null)
        {
            _backgroundExecutor = backgroundExecutor;
            _httpClientFactory = httpClientFactory;
            _accountService = accountService;
            _logger = Log.Logger;

            // Bot 消息监听器
            var setting = GlobalConfiguration.Setting;
            WebProxy webProxy = null;
            if (!string.IsNullOrEmpty(setting.Proxy?.Host))
            {
                webProxy = new WebProxy(setting.Proxy.Host, setting.Proxy.Port ?? 80);
            }

            var hch = new HttpClientHandler
            {
                UseProxy = webProxy != null,
                Proxy = webProxy
            };

            _httpClient = new HttpClient(hch)
            {
                Timeout = TimeSpan.FromMinutes(10),
            };

            _paramsMap = paramsMap;

            _account = account;
            SubscribeToAccount(_account);

            _notifyService = notifyService;

            var discordServer = DiscordHelper.GetServer();

            _discordInteractionUrl = $"{discordServer}/api/v9/interactions";
            _discordAttachmentUrl = $"{discordServer}/api/v9/channels/{account.ChannelId}/attachments";
            _discordMessageUrl = $"{discordServer}/api/v9/channels/{account.ChannelId}/messages";

            // 放大队列
            _upscaleQueue = new RedisQueue<TaskInfoQueue>(RedisHelper.Instance, $"upscale:{account.ChannelId}");

            // 慢速队列
            _relaxQueue = new RedisQueue<TaskInfoQueue>(RedisHelper.Instance, $"relax:{account.ChannelId}", account.RelaxQueueSize);

            // 默认/快速队列
            _defaultOrFastQueue = new RedisQueue<TaskInfoQueue>(RedisHelper.Instance, $"fast:{account.ChannelId}", account.QueueSize);

            // 图生文队列
            _describeQueue = new RedisQueue<TaskInfoQueue>(RedisHelper.Instance, $"describe:{account.ChannelId}", account.QueueSize);

            // 慢速并发
            _relaxConcurrent = new RedisConcurrent(RedisHelper.Instance, $"relax:{account.ChannelId}");

            // 默认/快速并发
            _defaultOrFastConcurrent = new RedisConcurrent(RedisHelper.Instance, $"fast:{account.ChannelId}");

            // 图生文并发
            _describeConcurrent = new RedisConcurrent(RedisHelper.Instance, $"describe:{account.ChannelId}");

            // 后台任务
            // 后台任务取消 token
            _longToken = new CancellationTokenSource();
            _longTask = new Task(async () => { await Running(); }, _longToken.Token, TaskCreationOptions.LongRunning);
            _longTask.Start();

            if (account.IsYouChuan || account.IsOfficial)
            {
                _ymTaskService = new YmTaskService(account, this, _httpClientFactory, _longToken.Token);
            }
            else if (account.IsDiscord && !string.IsNullOrWhiteSpace(account.Cookie))
            {
                // 当 discord 账号有 cookie 时
                _ymTaskService = new YmTaskService(account, this, _httpClientFactory, _longToken.Token);
            }
        }

        private void SubscribeToAccount(DiscordAccount account)
        {
            // 把 handler 保存到局部变量以便 later 能取消订阅
            Action handler = null!;

            // 使用捕获的 localOld 保证处理时能定位到当时订阅的实例
            var localOld = account;
            handler = () =>
            {
                try
                {
                    // 从存储取最新数据
                    var acc = _freeSql.Get<DiscordAccount>(localOld.Id);
                    if (acc != null && !ReferenceEquals(localOld, acc))
                    {
                        // 初始化子频道
                        acc.InitSubChannels();

                        // 在替换订阅之前，先从旧实例取消订阅
                        lock (_accountLock)
                        {
                            localOld.ClearCacheEvent -= handler;
                            _account = acc; // 替换字段

                            // 为新实例订阅同一个 handler（注意这里订阅的是 acc）
                            acc.ClearCacheEvent += handler;

                            _logger.Information("账号信息已更新订阅 {@0}", acc.ChannelId);
                        }
                    }
                    // 如果账号被删除了
                    else if (acc == null)
                    {
                        IsInit = false;
                    }
                }
                catch (Exception ex)
                {
                    // 记录异常，避免抛出导致发布者中断
                    _logger.Error(ex, "订阅账号信息变更失败。 {@0}", localOld.Id);
                }
            };

            // 进行初次订阅
            account.ClearCacheEvent += handler;
        }

        /// <summary>
        /// 默认会话ID。
        /// </summary>
        public string DefaultSessionId { get; set; } = "f1a313a09ce079ce252459dc70231f30";

        /// <summary>
        /// WebSocket管理器。
        /// </summary>
        public DiscordWebSocketService Wss { get; set; }

        /// <summary>
        /// 获取Discord账号信息。
        /// </summary>
        /// <returns>Discord账号</returns>
        public DiscordAccount Account => _account;

        /// <summary>
        /// 获取实例ID（由于 ChannelId 不可修改，因此使用原始值即可）
        /// </summary>
        /// <returns>实例ID</returns>
        public string ChannelId => Account.ChannelId;

        /// <summary>
        /// 快速可用剩余次数
        /// </summary>
        public int FastAvailableCount => CounterHelper.GetFastTaskAvailableCount(_account.ChannelId);

        /// <summary>
        /// 判断悠船是否允许慢速（实时读取 Redis）。
        /// </summary>
        /// <returns>是否允许慢速。</returns>
        public bool IsYouChuanAllowRelax() => IsYouChuanAllowRelax(new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据判断悠船是否允许慢速。
        /// </summary>
        /// <param name="values">运行态数据。</param>
        /// <returns>是否允许慢速。</returns>
        internal bool IsYouChuanAllowRelax(IAccountRuntimeValues values) => AccountSelectionEvaluator.IsYouChuanAllowRelax(Account, values);

        /// <summary>
        /// 判断是否允许生成视频（实时读取 Redis）。
        /// </summary>
        /// <param name="mode">速度模式。</param>
        /// <returns>是否允许生成视频。</returns>
        public bool IsAllowGenerateVideo(GenerationSpeedMode mode) => IsAllowGenerateVideo(mode, new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据判断是否允许生成视频。
        /// </summary>
        /// <param name="mode">速度模式。</param>
        /// <param name="values">运行态数据。</param>
        /// <returns>是否允许生成视频。</returns>
        internal bool IsAllowGenerateVideo(GenerationSpeedMode mode, IAccountRuntimeValues values) => AccountSelectionEvaluator.IsAllowGenerateVideo(Account, mode, values);

        /// <summary>
        /// 判断是否允许图生文（实时读取 Redis）。
        /// </summary>
        /// <returns>是否允许图生文。</returns>
        public bool IsAllowDescribe() => IsAllowDescribe(new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据判断是否允许图生文。
        /// </summary>
        /// <param name="values">运行态数据。</param>
        /// <returns>是否允许图生文。</returns>
        internal bool IsAllowDescribe(IAccountRuntimeValues values) => AccountSelectionEvaluator.IsAllowDescribe(Account, values);

        /// <summary>
        /// 扣减快速
        /// </summary>
        /// <param name="value"></param>
        public void DecreaseFastAvailableCount(int value)
        {
            //if (value <= 0 || FastAvailableCount <= 0)
            //{
            //    return;
            //}

            //var newValue = FastAvailableCount - value;
            //FastAvailableCount = Math.Max(0, newValue);

            //_logger.Information("账号 {@0} 扣减快速剩余次数 {@1}，预估当前剩余次数 {@2}", Account.ChannelId, value, FastAvailableCount);
        }

        /// <summary>
        /// 扣减悠船慢速
        /// </summary>
        /// <param name="value"></param>
        public void DecreaseYouchuanRelaxAvailableCount(int value)
        {
            //if (!Account.IsYouChuan || YouchuanRelaxAvailableCount <= 0 || value <= 0)
            //{
            //    return;
            //}

            //var newValue = YouchuanRelaxAvailableCount - value;

            //YouchuanRelaxAvailableCount = Math.Max(0, newValue);

            //_logger.Information("账号 {@0} 扣减悠船慢速剩余次数 {@1}，预估当前剩余次数 {@2}", Account.ChannelId, value, YouchuanRelaxAvailableCount);
        }

        /// <summary>
        /// 是否已初始化完成
        /// </summary>
        public bool IsInit { get; set; }

        /// <summary>
        /// 判断实例是否存活。
        /// 实时路径逐项访问 Redis；批量选号路径使用 <see cref="IsAlivePrecheck"/> + 快照。
        /// </summary>
        public bool IsAlive => IsAliveWithValues(new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据判断实例是否存活。
        /// </summary>
        /// <param name="values">运行态数据。</param>
        /// <returns>是否存活。</returns>
        internal bool IsAliveWithValues(IAccountRuntimeValues values)
        {
            var acc = Account;

            if (acc == null || acc.Enable != true || !IsInit)
            {
                return false;
            }

            if (!values.HasFastAvailableCount)
            {
                return false;
            }

            return HasValidSession();
        }

        /// <summary>
        /// 不访问 Redis 的存活前置判断：账号启用且已初始化。
        /// 登录会话、Discord WS 和 Lock 由批量加载器在 pipeline 完成后最终判断，
        /// 避免在 Lock/Token 状态变化时提前跳过账号。
        /// </summary>
        /// <returns>前置判断是否通过。</returns>
        internal bool IsAlivePrecheck()
        {
            var acc = Account;
            return acc != null && acc.Enable == true && IsInit;
        }

        /// <summary>
        /// 判断当前账号的登录会话是否有效（只读内存，不访问 Redis）。
        /// Discord 只判断 Lock；WS 连接状态由快照/实时 WS 检查补充。
        /// </summary>
        /// <returns>会话是否有效。</returns>
        internal bool IsSessionValidInMemory()
        {
            var acc = Account;
            if (acc == null)
            {
                return false;
            }

            if (acc.IsYouChuan)
            {
                return !string.IsNullOrWhiteSpace(_ymTaskService?.YouChuanToken);
            }

            if (acc.IsOfficial)
            {
                return !string.IsNullOrWhiteSpace(_ymTaskService?.OfficialToken);
            }

            if (acc.IsDiscord)
            {
                return acc.Lock == false;
            }

            return false;
        }

        /// <summary>
        /// 判断当前账号的登录会话是否有效（Discord 额外检查 WS 状态，实时读取 Redis）。
        /// </summary>
        /// <returns>会话是否有效。</returns>
        private bool HasValidSession()
        {
            var acc = Account;
            if (acc == null)
            {
                return false;
            }

            if (acc.IsYouChuan)
            {
                return !string.IsNullOrWhiteSpace(_ymTaskService?.YouChuanToken);
            }

            if (acc.IsOfficial)
            {
                return !string.IsNullOrWhiteSpace(_ymTaskService?.OfficialToken);
            }

            if (acc.IsDiscord)
            {
                // 保持原判断顺序：WS 已建立、未在连接中、且没有被锁定
                return DiscordWebSocketService.IsInitConnect(acc) && !DiscordWebSocketService.IsInitConnecting(acc) && acc.Lock == false;
            }

            return false;
        }

        /// <summary>
        /// 悠船 / 官方任务处理
        /// </summary>
        public IYmTaskService YmTaskService => _ymTaskService;

        /// <summary>
        /// 悠船登录
        /// </summary>
        /// <returns></returns>
        public async Task YouChuanLogin()
        {
            await _ymTaskService.YouChuanLogin();
        }

        /// <summary>
        /// 获取正在运行的任务列表。
        /// </summary>
        /// <returns>正在运行的任务列表</returns>
        public List<TaskInfo> GetRunningTasks() => _runningTasks.Values.ToList();

        /// <summary>
        /// 获取正在运行的任务数量（实时读取 Redis）。
        /// </summary>
        public int GetRunningTaskCount => AccountSelectionEvaluator.GetRunningTaskCount(Account, new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据获取正在运行的任务数量。
        /// </summary>
        /// <param name="values">运行态数据。</param>
        /// <returns>并发任务数。</returns>
        internal int GetRunningTaskCountFromValues(IAccountRuntimeValues values) => AccountSelectionEvaluator.GetRunningTaskCount(Account, values);

        /// <summary>
        /// 获取队列中的任务数量（实时读取 Redis）。
        /// </summary>
        public int GetQueueTaskCount => AccountSelectionEvaluator.GetQueueTaskCount(Account, new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据获取队列中的任务数量。
        /// </summary>
        /// <param name="values">运行态数据。</param>
        /// <returns>队列任务数。</returns>
        internal int GetQueueTaskCountFromValues(IAccountRuntimeValues values) => AccountSelectionEvaluator.GetQueueTaskCount(Account, values);

        /// <summary>
        /// 根据速度模式判断是否允许继续绘图，不判断放大任务（实时读取 Redis）。
        /// </summary>
        /// <param name="mode">速度模式。</param>
        /// <returns>是否允许继续。</returns>
        public bool IsAllowContinue(GenerationSpeedMode mode) => IsAllowContinue(mode, new LiveAccountRuntimeValues(this));

        /// <summary>
        /// 使用指定运行态数据判断是否允许继续绘图。
        /// </summary>
        /// <param name="mode">速度模式。</param>
        /// <param name="values">运行态数据。</param>
        /// <returns>是否允许继续。</returns>
        internal bool IsAllowContinue(GenerationSpeedMode mode, IAccountRuntimeValues values) => AccountSelectionEvaluator.IsAllowContinue(Account, mode, values);

        /// <summary>
        /// 实时运行态读取器：逐项访问 Redis，保持原有按需读取语义；批量选号使用快照替代。
        /// </summary>
        private sealed class LiveAccountRuntimeValues : IAccountRuntimeValues
        {
            private readonly DiscordService _service;

            /// <summary>
            /// 创建实时运行态读取器。
            /// </summary>
            /// <param name="service">所属实例。</param>
            public LiveAccountRuntimeValues(DiscordService service) => _service = service;

            /// <inheritdoc />
            public bool HasFastAvailableCount => CounterHelper.HasFastTaskAvailableCount(_service.ChannelId);

            /// <inheritdoc />
            public int FastAvailableCount => CounterHelper.GetFastTaskAvailableCount(_service.ChannelId);

            /// <inheritdoc />
            public int RelaxCount => CounterHelper.GetYouchuanRelaxCount(_service.ChannelId);

            /// <inheritdoc />
            public int TodayCount(GenerationSpeedMode mode) => CounterHelper.GetAccountTodayTotalCount(_service.ChannelId, mode);

            /// <inheritdoc />
            public int DescribeCount => CounterHelper.GetDescribeCount(_service.ChannelId);

            /// <inheritdoc />
            public int FastQueueCount => _service._defaultOrFastQueue.Count();

            /// <inheritdoc />
            public int RelaxQueueCount => _service._relaxQueue.Count();

            /// <inheritdoc />
            public int DescribeQueueCount => _service._describeQueue.Count();

            /// <inheritdoc />
            public int FastConcurrency => _service._defaultOrFastConcurrent.GetConcurrency(_service.Account.CoreSize);

            /// <inheritdoc />
            public int RelaxConcurrency => _service._relaxConcurrent.GetConcurrency(_service.Account.RelaxCoreSize);

            /// <inheritdoc />
            public int DescribeConcurrency => _service._describeConcurrent.GetConcurrency(_service.Account.CoreSize);
        }

        /// <summary>
        /// 快速/默认队列 key（不含全局前缀）。
        /// </summary>
        string IAccountRuntimeKeyProvider.FastQueueKey => _defaultOrFastQueue.Key;

        /// <summary>
        /// 悠船慢速队列 key（不含全局前缀）。
        /// </summary>
        string IAccountRuntimeKeyProvider.RelaxQueueKey => _relaxQueue.Key;

        /// <summary>
        /// 图生文队列 key（不含全局前缀）。
        /// </summary>
        string IAccountRuntimeKeyProvider.DescribeQueueKey => _describeQueue.Key;

        /// <summary>
        /// 获取快速并发槽位 key（不含全局前缀）。
        /// </summary>
        /// <param name="index">槽位序号。</param>
        /// <returns>槽位 key。</returns>
        string IAccountRuntimeKeyProvider.GetFastConcurrencyKey(int index) => _defaultOrFastConcurrent.GetTokenKey(index);

        /// <summary>
        /// 获取悠船慢速并发槽位 key（不含全局前缀）。
        /// </summary>
        /// <param name="index">槽位序号。</param>
        /// <returns>槽位 key。</returns>
        string IAccountRuntimeKeyProvider.GetRelaxConcurrencyKey(int index) => _relaxConcurrent.GetTokenKey(index);

        /// <summary>
        /// 获取图生文并发槽位 key（不含全局前缀）。
        /// </summary>
        /// <param name="index">槽位序号。</param>
        /// <returns>槽位 key。</returns>
        string IAccountRuntimeKeyProvider.GetDescribeConcurrencyKey(int index) => _describeConcurrent.GetTokenKey(index);

        /// <summary>
        /// 获取图片 seed
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task GetSeed(TaskInfo task)
        {
            if (task == null || string.IsNullOrWhiteSpace(task.Id))
            {
                return;
            }

            // 确保最大并行数，不超过 N
            await _seekParallelLock.LockAsync();

            try
            {
                await using var lockHandle = await AdaptiveLock.LockAsync($"GetSeed:{task.Id}", 30);
                if (!lockHandle.IsAcquired)
                {
                    // 没有获取到锁，直接返回
                    return;
                }

                task = _freeSql.Get<TaskInfo>(task.Id);
                if (task == null)
                {
                    return;
                }
                if (!string.IsNullOrWhiteSpace(task.Seed))
                {
                    return;
                }

                // 如果是悠船或官方
                if (task.IsPartner || task.IsOfficial)
                {
                    var seek = await YmTaskService.GetSeed(task);
                    if (!string.IsNullOrWhiteSpace(seek))
                    {
                        task.Seed = seek;
                    }
                    else
                    {
                        task.SeedError = "未找到 seed";
                    }
                    return;
                }

                // 请配置私聊频道
                var privateChannelId = string.Empty;
                if ((task.RealBotType ?? task.BotType) == EBotType.MID_JOURNEY)
                {
                    privateChannelId = Account.PrivateChannelId;
                }
                else
                {
                    privateChannelId = Account.NijiBotChannelId;
                }

                if (string.IsNullOrWhiteSpace(privateChannelId))
                {
                    task.SeedError = "请配置私聊频道";
                    return;
                }

                _runningTasks.TryAdd(task.Id, task);
                GlobalRunningTasks.TryAdd(task.Id, task);

                var hash = task.GetProperty<string>(Constants.TASK_PROPERTY_MESSAGE_HASH, default);

                var nonce = SnowFlake.NextId();
                task.Nonce = nonce;
                task.SetProperty(Constants.TASK_PROPERTY_NONCE, nonce);

                // /show job_id
                // https://discord.com/api/v9/interactions
                var res = await SeedAsync(hash, nonce, task.RealBotType ?? task.BotType);
                if (res.Code != ReturnCode.SUCCESS)
                {
                    task.SeedError = res.Description;
                    return;
                }

                // 等待获取 seed messageId
                // 等待最大超时 5min
                var sw = new Stopwatch();
                sw.Start();

                do
                {
                    await Task.Delay(Random.Shared.Next(100, 500));
                    task = GetRunningTask(task.Id);

                    if (string.IsNullOrWhiteSpace(task.SeedMessageId))
                    {
                        if (sw.ElapsedMilliseconds > 1000 * 60 * 3)
                        {
                            task.SeedError = "超时，未找到 seed messageId";
                            return;
                        }
                    }
                } while (string.IsNullOrWhiteSpace(task.SeedMessageId));

                // 添加反应
                // https://discord.com/api/v9/channels/1256495659683676190/messages/1260598192333127701/reactions/✉️/@me?location=Message&type=0
                var url = $"https://discord.com/api/v9/channels/{privateChannelId}/messages/{task.SeedMessageId}/reactions/%E2%9C%89%EF%B8%8F/%40me?location=Message&type=0";
                var msgRes = await SeedMessagesAsync(url);
                if (msgRes.Code != ReturnCode.SUCCESS)
                {
                    task.SeedError = res.Description;
                    return;
                }

                sw.Start();
                do
                {
                    await Task.Delay(Random.Shared.Next(500, 1000));

                    task = GetRunningTask(task.Id);

                    if (string.IsNullOrWhiteSpace(task.Seed))
                    {
                        if (sw.ElapsedMilliseconds > 1000 * 60 * 3)
                        {
                            task.SeedError = "超时，未找到 seed";
                            return;
                        }
                    }
                } while (string.IsNullOrWhiteSpace(task.Seed));
            }
            finally
            {
                _seekParallelLock.Unlock();

                _runningTasks.TryRemove(task.Id, out _);
                GlobalRunningTasks.TryRemove(task.Id, out _);

                _freeSql.Update("Seed,SeedError,SeedMessageId", task);
            }
        }

        /// <summary>
        /// 通知 redis 信号可以立即继续了
        /// </summary>
        public void NotifyRedisJob()
        {
            lock (_redisJobLock)
            {
                // 释放信号量
                if (_redisJobSignal.CurrentCount == 0)
                {
                    _redisJobSignal.Release();
                }
            }
        }

        /// <summary>
        /// 提交任务前休眠
        /// </summary>
        /// <returns></returns>
        private async Task AccountBeforeDelay()
        {
            if (Account.IsYouChuan)
            {
                return;
            }

            // 账号休眠
            var preSleep = Account.Interval;
            if (preSleep <= 0m)
            {
                preSleep = 0m;
            }

            // 提交任务前间隔
            // 当一个作业完成后，是否先等待一段时间再提交下一个作业
            if (preSleep > 0)
            {
                await Task.Delay((int)(preSleep * 1000));
            }
        }

        /// <summary>
        /// 提交任务后休眠
        /// </summary>
        /// <param name="isPicReader"></param>
        /// <returns></returns>
        private async Task AccountAfterDelay(bool isPicReader = false)
        {
            if (Account.IsYouChuan)
            {
                return;
            }

            // 计算执行后的间隔
            var acc = Account;

            var min = acc.AfterIntervalMin;
            var max = acc.AfterIntervalMax;

            // 计算 min ~ max随机数
            var afterInterval = 1200;
            if (max > min && min >= 0m)
            {
                afterInterval = new Random().Next((int)(min * 1000), (int)(max * 1000));
            }
            else if (max == min && min >= 0m)
            {
                afterInterval = (int)(min * 1000);
            }

            if (isPicReader)
            {
                // 批量任务操作提交间隔 1.2s + 6.8s
                await Task.Delay(afterInterval + 6800);
            }
            else
            {
                await Task.Delay(afterInterval);
            }
        }

        /// <summary>
        /// 后台服务执行任务
        /// </summary>
        private async Task Running()
        {
            // 程序启动后，如果开启了 redis 则将未开始、已提交、执行中 最近12小时的任务重新加入到队列
            try
            {
                // 预估恢复队列数 * 超时时间的任务
                var hour = -1 * 12;
                var agoTime = new DateTimeOffset(DateTime.Now.AddHours(hour)).ToUnixTimeMilliseconds();
                var list = _freeSql.Select<TaskInfo>()
                    .Where(c => c.InstanceId == Account.ChannelId && c.SubmitTime >= agoTime && c.Status != TaskStatus.CANCEL && c.Status != TaskStatus.FAILURE && c.Status != TaskStatus.MODAL && c.Status != TaskStatus.SUCCESS)
                    .ToList();

                _logger.Information("重启恢复作业账号 {@0} 任务数 {@1}", Account.ChannelId, list.Count);

                if (list.Count > 0)
                {
                    // 获取所有慢速队列任务
                    var relaxItems = _relaxQueue.Items();
                    var fastItems = _defaultOrFastQueue.Items();

                    foreach (var item in list)
                    {
                        if (item.IsPartnerRelax)
                        {
                            if (relaxItems.Any(c => c?.Info?.Id == item.Id))
                            {
                                continue;
                            }

                            // 强制加入慢速队列
                            var success = await _relaxQueue.EnqueueAsync(new TaskInfoQueue()
                            {
                                Info = item,
                                Function = TaskInfoQueueFunction.REFRESH,
                            }, Account.RelaxQueueSize, 10, true);

                            _logger.Information("重启加入慢速队列任务 {@0} - {@1} - {@2}", Account.ChannelId, item.Id, success);
                        }
                        else
                        {
                            if (fastItems.Any(c => c?.Info?.Id == item.Id))
                            {
                                continue;
                            }

                            // 强制加入快速队列
                            var success = await _defaultOrFastQueue.EnqueueAsync(new TaskInfoQueue()
                            {
                                Info = item,
                                Function = TaskInfoQueueFunction.REFRESH,
                            }, Account.QueueSize, 10, true);

                            _logger.Information("重启加入快速队列任务 {@0} - {@1} - {@2}", Account.ChannelId, item.Id, success);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "重启首次恢复作业异常 {@0}", ChannelId);
            }

            var token = _longToken.Token;

            if (GlobalConfiguration.GlobalMaxConcurrent != 0)
            {
                var globalLock = GlobalConfiguration.GlobalLock;

                while (!token.IsCancellationRequested)
                {
                    //// ═══ 迁移后（using 自动释放，不会遗漏）═══
                    //AsyncParallelLock.LockHandle globalHandle = null;
                    //if (globalLimit > 0)
                    //{
                    //    globalHandle = await globalLock.AcquireAsync(token);
                    //}
                    //try
                    //{
                    //    // 业务逻辑...
                    //}
                    //finally
                    //{
                    //    globalHandle?.Dispose(); // 幂等，null 安全
                    //}

                    //// ═══ 最简写法（如果总是需要获取锁）═══
                    //using (await globalLock.AcquireAsync(token))
                    //{
                    //    // 业务逻辑...
                    //}

                    //// ═══ 带超时 ═══
                    //using (var handle = await globalLock.TryAcquireAsync(TimeSpan.FromSeconds(5), token))
                    //{
                    //    if (handle.IsAcquired)
                    //    {
                    //        // 业务逻辑...
                    //    }
                    //}

                    try
                    {
                        // 判断当前实例是否可用，实例不可用时，不消费作业
                        while (!IsAlive)
                        {
                            await Task.Delay(1000 * 10, token);
                        }

                        // 如果是 disocrd 账号，判断是否当前服务器建立了 WS 连接，不建立 WS 连接不处理任务
                        if (Account.IsDiscord)
                        {
                            while (Wss == null || !Wss.Running || !IsAlive)
                            {
                                await Task.Delay(1000 * 10, token);
                            }
                        }

                        //// 全局锁日志
                        //if (globalLock != null && globalLock.CurrentlyHeldCount > 0 || globalLock.WaitingCount > 0)
                        //{
                        //    Log.Information("全局锁状态 - 可用数: {0}, 已用数: {1}, 等待数: {2}, 最大数: {3}",
                        //        globalLock.AvailableCount,
                        //        globalLock.CurrentlyHeldCount,
                        //        globalLock.WaitingCount,
                        //        globalLock.MaxParallelism);
                        //}

                        // 是否立即执行下一个任务
                        var isContinueNext = false;

                        // 放大任务队列，不判断并发数
                        if (Account.IsYouChuan || Account.IsOfficial)
                        {
                            // 悠船 | 官方立即执行全部放大任务
                            //var upscaleQueueCount = 0;
                            //do
                            //{
                            //    upscaleQueueCount = await _upscaleQueue.CountAsync();
                            //    if (upscaleQueueCount > 0)
                            //    {
                            //        var req = await _upscaleQueue.DequeueAsync(token);
                            //        if (req?.Info != null)
                            //        {
                            //            // 使用 Task.Run 启动后台任务，避免阻塞主线程
                            //            _ = Task.Run(async () =>
                            //            {
                            //                try
                            //                {
                            //                    await RedisQueueUpdateProgress(req);
                            //                }
                            //                finally
                            //                {
                            //                    // 由于不占用并发锁，所以不需要释放锁通知
                            //                }
                            //            }, token);
                            //        }
                            //    }
                            //} while (upscaleQueueCount > 1);

                            do
                            {
                                var upscaleMore = await TryConsumeQueue(
                                    _upscaleQueue, null, globalLock,
                                    0, token, "放大(悠船/官方)", isPicReader: false);
                                if (!upscaleMore)
                                {
                                    break;
                                }
                            } while (true);
                        }
                        else
                        {
                            // Discord 放大任务插队优先执行
                            //var upscaleQueueCount = await _upscaleQueue.CountAsync();
                            //if (upscaleQueueCount > 0)
                            //{
                            //    var req = await _upscaleQueue.DequeueAsync(token);
                            //    if (req?.Info != null)
                            //    {
                            //        // 如果队列中还有任务
                            //        isContinueNext = isContinueNext || upscaleQueueCount > 1;

                            //        // 在执行前休眠，由于消息已经取出来了，但是还没有消费或提交，如果服务器突然宕机，可能会导致提交参数丢失
                            //        await AccountBeforeDelay();

                            //        // 使用 Task.Run 启动后台任务，避免阻塞主线程
                            //        _ = Task.Run(async () =>
                            //        {
                            //            try
                            //            {
                            //                await RedisQueueUpdateProgress(req);
                            //            }
                            //            finally
                            //            {
                            //                // 由于不占用并发锁，所以不需要释放锁通知
                            //            }
                            //        }, token);

                            //        await AccountAfterDelay();
                            //    }
                            //}

                            var upscaleMore = await TryConsumeQueue(
                                _upscaleQueue, null, globalLock,
                                0, token, "放大(Discord)", isPicReader: false);
                            isContinueNext = isContinueNext || upscaleMore;
                        }

                        // ═══ 图生文队列 ═══
                        var describeMore = await TryConsumeQueue(
                            _describeQueue, _describeConcurrent, globalLock,
                            Account.CoreSize, token, "图生文", isPicReader: true);
                        isContinueNext = isContinueNext || describeMore;

                        // ═══ 快速队列 ═══
                        var fastMore = await TryConsumeQueue(
                            _defaultOrFastQueue, _defaultOrFastConcurrent, globalLock,
                            Account.CoreSize, token, "快速");
                        isContinueNext = isContinueNext || fastMore;

                        // ═══ 慢速队列（悠船）═══
                        if (Account.IsYouChuan)
                        {
                            var relaxMore = await TryConsumeQueue(
                                _relaxQueue, _relaxConcurrent, globalLock,
                                Account.RelaxCoreSize, token, "悠船慢速");
                            isContinueNext = isContinueNext || relaxMore;
                        }

                        //// 图生文队列任务处理
                        //var describeQueueCount = await _describeQueue.CountAsync();
                        //if (describeQueueCount > 0)
                        //{
                        //    // 先尝试获取并发锁
                        //    var globalHandle = await globalLock?.AcquireAsync(token);
                        //    var lockObj = _describeConcurrent.TryLock(Account.CoreSize);
                        //    if (lockObj != null)
                        //    {
                        //        // 如果队列中还有任务，并且获取到锁
                        //        isContinueNext = isContinueNext || describeQueueCount > 1;
                        //        // 内部已经控制了并发和阻塞，这里只需循环调用
                        //        var req = await _describeQueue.DequeueAsync(token);
                        //        if (req?.Info != null)
                        //        {
                        //            // 在执行前休眠，由于消息已经取出来了，但是还没有消费或提交，如果服务器突然宕机，可能会导致提交参数丢失
                        //            await AccountBeforeDelay();
                        //            // 使用 Task.Run 启动后台任务，避免阻塞主线程
                        //            _ = Task.Run(async () =>
                        //            {
                        //                try
                        //                {
                        //                    await RedisQueueUpdateProgress(req);
                        //                }
                        //                finally
                        //                {
                        //                    // 释放锁
                        //                    lockObj.Dispose();
                        //                    globalHandle?.Dispose();

                        //                    // 发送锁我已经释放了
                        //                    var notification = new RedisNotification
                        //                    {
                        //                        Type = ENotificationType.DisposeLock,
                        //                        ChannelId = ChannelId,
                        //                        TaskInfoId = req?.Info?.Id
                        //                    };
                        //                    RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());
                        //                }
                        //            }, token);
                        //            await AccountAfterDelay();
                        //        }
                        //        else
                        //        {
                        //            // 释放锁
                        //            lockObj.Dispose();
                        //            globalHandle?.Dispose();

                        //            // 发送锁我已经释放了
                        //            var notification = new RedisNotification
                        //            {
                        //                Type = ENotificationType.DisposeLock,
                        //                ChannelId = ChannelId,
                        //                TaskInfoId = req?.Info?.Id
                        //            };
                        //            RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());

                        //            // 中文日志
                        //            Log.Warning("Redis 图生文队列出队为空 {@0}", Account.ChannelId);
                        //        }
                        //    }
                        //}

                        //// 从快速队列获取任务
                        //var queueCount = await _defaultOrFastQueue.CountAsync();
                        //if (queueCount > 0)
                        //{
                        //    // 先尝试获取并发锁
                        //    var globalHandle = await globalLock?.AcquireAsync(token);
                        //    var lockObj = _defaultOrFastConcurrent.TryLock(Account.CoreSize);
                        //    if (lockObj != null)
                        //    {
                        //        // 如果队列中还有任务，并且获取到锁
                        //        isContinueNext = isContinueNext || queueCount > 1;

                        //        // 内部已经控制了并发和阻塞，这里只需循环调用
                        //        var req = await _defaultOrFastQueue.DequeueAsync(token);
                        //        if (req?.Info != null)
                        //        {
                        //            // 在执行前休眠，由于消息已经取出来了，但是还没有消费或提交，如果服务器突然宕机，可能会导致提交参数丢失
                        //            await AccountBeforeDelay();

                        //            // 使用 Task.Run 启动后台任务，避免阻塞主线程
                        //            _ = Task.Run(async () =>
                        //            {
                        //                try
                        //                {
                        //                    await RedisQueueUpdateProgress(req);
                        //                }
                        //                finally
                        //                {
                        //                    // 释放锁
                        //                    lockObj.Dispose();
                        //                    globalHandle?.Dispose();

                        //                    // 发送锁我已经释放了
                        //                    var notification = new RedisNotification
                        //                    {
                        //                        Type = ENotificationType.DisposeLock,
                        //                        ChannelId = ChannelId,
                        //                        TaskInfoId = req?.Info?.Id
                        //                    };
                        //                    RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());
                        //                }
                        //            }, token);

                        //            await AccountAfterDelay();
                        //        }
                        //        else
                        //        {
                        //            // 释放锁
                        //            lockObj.Dispose();
                        //            globalHandle?.Dispose();

                        //            // 发送锁我已经释放了
                        //            var notification = new RedisNotification
                        //            {
                        //                Type = ENotificationType.DisposeLock,
                        //                ChannelId = ChannelId,
                        //                TaskInfoId = req?.Info?.Id
                        //            };
                        //            RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());

                        //            // 中文日志
                        //            Log.Warning("Redis 默认队列出队为空 {@0}", Account.ChannelId);
                        //        }
                        //    }
                        //}

                        //// 只有悠船才有慢速队列
                        //// 是否立即执行下一个慢速任务
                        //var relaxQueueCount = 0;
                        //if (Account.IsYouChuan)
                        //{
                        //    // 从放松队列获取任务
                        //    relaxQueueCount = await _relaxQueue.CountAsync();
                        //    if (relaxQueueCount > 0)
                        //    {
                        //        // 先尝试获取并发锁
                        //        var globalHandle = await globalLock?.AcquireAsync(token);
                        //        var lockObj = _relaxConcurrent.TryLock(Account.RelaxCoreSize);
                        //        if (lockObj != null)
                        //        {
                        //            // 如果队列中还有任务，并且获取到锁
                        //            isContinueNext = isContinueNext || relaxQueueCount > 1;

                        //            // 内部已经控制了并发和阻塞，这里只需循环调用
                        //            var req = await _relaxQueue.DequeueAsync(token);
                        //            if (req?.Info != null)
                        //            {
                        //                // 使用 Task.Run 启动后台任务，避免阻塞主线程
                        //                _ = Task.Run(async () =>
                        //                {
                        //                    try
                        //                    {
                        //                        await RedisQueueUpdateProgress(req);
                        //                    }
                        //                    finally
                        //                    {
                        //                        // 释放锁
                        //                        lockObj.Dispose();
                        //                        globalHandle?.Dispose();

                        //                        // 发送锁我已经释放了
                        //                        var notification = new RedisNotification
                        //                        {
                        //                            Type = ENotificationType.DisposeLock,
                        //                            ChannelId = ChannelId,
                        //                            TaskInfoId = req?.Info?.Id
                        //                        };
                        //                        RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());
                        //                    }
                        //                }, token);

                        //                await AccountAfterDelay();
                        //            }
                        //            else
                        //            {
                        //                // 释放锁
                        //                lockObj.Dispose();
                        //                globalHandle?.Dispose();

                        //                // 发送锁我已经释放了
                        //                var notification = new RedisNotification
                        //                {
                        //                    Type = ENotificationType.DisposeLock,
                        //                    ChannelId = ChannelId,
                        //                    TaskInfoId = req?.Info?.Id
                        //                };
                        //                RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());

                        //                // 中文日志
                        //                Log.Warning("Redis 慢速队列出队为空 {@0}", Account.ChannelId);
                        //            }
                        //        }
                        //    }
                        //}

                        //// 全局锁日志
                        //if (globalLock != null && globalLock.CurrentlyHeldCount > 0 || globalLock.WaitingCount > 0)
                        //{
                        //    Log.Information("全局锁状态 - 可用数: {0}, 已用数: {1}, 等待数: {2}, 最大数: {3}",
                        //        globalLock.AvailableCount,
                        //        globalLock.CurrentlyHeldCount,
                        //        globalLock.WaitingCount,
                        //        globalLock.MaxParallelism);
                        //}

                        // 队列可能还有任务时，立即执行下一次判断
                        if (isContinueNext)
                        {
                            await Task.Delay(200, token);
                        }
                        else
                        {
                            // 等待 10s 或收到信号唤醒
                            var signaled = await _redisJobSignal.WaitAsync(1000 * 10, token);
                            if (signaled)
                            {
                                // 由完成时/新任务信号量释放唤醒，立即执行
                                await Task.Delay(200, token);
                            }
                            else
                            {
                                // 超时唤醒，继续循环
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break; // 停止信号
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Redis Queue Worker Error");

                        // 防止死循环报错导致 CPU 飙升，加一个短暂延迟
                        await Task.Delay(1000 * 10, token);
                    }
                }
            }
        }

        /// <summary>
        /// 尝试从队列消费一个任务并提交到后台执行器
        /// </summary>
        private async Task<bool> TryConsumeQueue(
            RedisQueue<TaskInfoQueue> queue,
            RedisConcurrent concurrent,
            AsyncParallelLock globalLock,
            int coreSize,
            CancellationToken token,
            string queueName,
            bool isPicReader = false)
        {
            var count = await queue.CountAsync();
            if (count <= 0)
            {
                return false;
            }

            // 1. 全局锁
            // 当 globalLock 为 null 时，globalLock?.AcquireAsync(token) 返回 null，await null 在 C# 中实际上是合法的（等价于 await Task.CompletedTask 对于 Task<T> 返回 default），但这依赖于返回类型。
            // 如果返回的是 ValueTask<T> 或其他类型，行为可能不可预测。
            var globalHandle = globalLock == null ? null : await globalLock?.AcquireAsync(token);

            // 2. Redis 并发锁
            CSRedisClientLock lockObj = null;
            if (concurrent != null)
            {
                lockObj = concurrent.TryLock(coreSize);
                if (lockObj == null)
                {
                    globalHandle?.Dispose();
                    return false;
                }
            }

            // 3. 出队
            var req = await queue.DequeueAsync(token);
            if (req?.Info == null)
            {
                lockObj?.Dispose();
                globalHandle?.Dispose();

                Log.Warning("Redis {@0} 队列出队为空 {@1}", queueName, Account.ChannelId);

                return count > 1;
            }

            // 4. 前置延迟
            await AccountBeforeDelay();

            // 5. 提交到 Channel 执行器（锁的所有权转移给消费者）
            await _backgroundExecutor.PostAsync(new BackgroundWorkItem
            {
                WorkAsync = () => RedisQueueUpdateProgress(req),
                OnCompleted = () =>
                {
                    lockObj?.Dispose();
                    globalHandle?.Dispose();

                    PublishLockDisposed(req.Info.Id);

                    Log.Information("释放锁 - 完成 {@0} 任务, {@1} - {@2}", queueName, Account.ChannelId, req.Info.Id);

                    if (globalLock != null)
                    {
                        Log.Information("全局锁 - 可用数: {0}, 已用数: {1}, 等待数: {2}, 最大数: {3}",
                            globalLock.AvailableCount,
                            globalLock.CurrentlyHeldCount,
                            globalLock.WaitingCount,
                            globalLock.MaxParallelism);
                    }
                },
                Description = $"{queueName}:{req.Info.Id}"
            });

            // 6. 后置延迟
            await AccountAfterDelay(isPicReader);

            return count > 1;
        }

        private void PublishLockDisposed(string taskInfoId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(taskInfoId))
                {
                    return;
                }

                var notification = new RedisNotification
                {
                    Type = ENotificationType.DisposeLock,
                    ChannelId = ChannelId,
                    TaskInfoId = taskInfoId
                };
                RedisHelper.Publish(
                    RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL,
                    notification.ToJson());
            }
            catch (Exception ex)
            {
                Log.Error(ex, "发布锁释放通知异常 {@0}", ChannelId);
            }
        }

        /// <summary>
        /// 提交任务到 Redis 队列（入队前不保存到数据库）
        /// </summary>
        /// <param name="info"></param>
        /// <param name="discordSubmit"></param>
        /// <returns></returns>
        public async Task<SubmitResultVO> RedisEnqueue(TaskInfoQueue req)
        {
            if (req?.Info == null)
            {
                return SubmitResultVO.Fail(ReturnCode.FAILURE, "未知错误，请稍后重试");
            }

            var info = req.Info;
            info.InstanceId = ChannelId;

            try
            {
                var currentWaitNumbers = 0;

                // 如果是放大任务，则加入放大队列
                if (info.Action == TaskAction.UPSCALE)
                {
                    // 先保存到数据库，再加入到队列
                    _freeSql.Save(info);

                    // 放大队列允许溢出
                    var success = await _upscaleQueue.EnqueueAsync(req, -1, ignoreFull: true);
                    if (!success)
                    {
                        _freeSql.Delete(info);

                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }
                }
                else if (info.Action == TaskAction.DESCRIBE)
                {
                    // 在任务提交时，前面的的任务数量
                    currentWaitNumbers = await _describeQueue.CountAsync();
                    if (Account.QueueSize > 0 && currentWaitNumbers >= Account.QueueSize)
                    {
                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }

                    // 先保存到数据库，再加入到队列
                    _freeSql.Save(info);
                    var success = await _describeQueue.EnqueueAsync(req, Account.QueueSize);
                    if (!success)
                    {
                        _freeSql.Delete(info);

                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }
                }
                else if (info.IsPartnerRelax)
                {
                    // 在任务提交时，前面的的任务数量
                    currentWaitNumbers = await _relaxQueue.CountAsync();

                    if (Account.RelaxQueueSize > 0 && currentWaitNumbers >= Account.RelaxQueueSize)
                    {
                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }

                    // 先保存到数据库，再加入到队列
                    _freeSql.Save(info);
                    var success = await _relaxQueue.EnqueueAsync(req, Account.RelaxQueueSize);
                    if (!success)
                    {
                        _freeSql.Delete(info);

                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }
                }
                else
                {
                    // 在任务提交时，前面的的任务数量
                    currentWaitNumbers = await _defaultOrFastQueue.CountAsync();
                    if (Account.QueueSize > 0 && currentWaitNumbers >= Account.QueueSize)
                    {
                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }

                    // 先保存到数据库，再加入到队列
                    _freeSql.Save(info);
                    var success = await _defaultOrFastQueue.EnqueueAsync(req, Account.QueueSize);
                    if (!success)
                    {
                        _freeSql.Delete(info);

                        return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，队列已满，请稍后重试")
                            .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                    }
                }

                // 发送入队提醒
                var notification = new RedisNotification
                {
                    Type = ENotificationType.EnqueueTaskInfo,
                    ChannelId = ChannelId,
                    TaskInfoId = info.Id
                };
                RedisHelper.Publish(RedisHelper.Prefix + Constants.REDIS_NOTIFY_CHANNEL, notification.ToJson());

                if (currentWaitNumbers == 0)
                {
                    return SubmitResultVO.Of(ReturnCode.SUCCESS, "提交成功", info.Id)
                        .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                }
                else
                {
                    return SubmitResultVO.Of(ReturnCode.IN_QUEUE, $"排队中，前面还有{currentWaitNumbers}个任务", info.Id)
                        .SetProperty("numberOfQueues", currentWaitNumbers)
                        .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, "submit task error");

                _freeSql.Delete(info);

                return SubmitResultVO.Fail(ReturnCode.FAILURE, "提交失败，系统异常")
                    .SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, ChannelId);
            }
        }

        /// <summary>
        /// 翻译提示词
        /// </summary>
        /// <param name="prompt">提示词</param>
        /// <param name="botType"></param>
        /// <returns>翻译后的提示词</returns>
        private string TranslatePrompt(string prompt, EBotType botType)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return prompt;
            }

            var translateService = GlobalConfiguration.TranslateService;
            var setting = GlobalConfiguration.Setting;

            if (translateService == null || setting.TranslateWay == TranslateWay.NULL || !translateService.ContainsChinese(prompt))
            {
                return prompt;
            }

            // 未开启 mj 翻译
            if (botType == EBotType.MID_JOURNEY && !setting.EnableMjTranslate)
            {
                return prompt;
            }
            // 未开启 niji 翻译
            else if (botType == EBotType.NIJI_JOURNEY && !setting.EnableNijiTranslate)
            {
                return prompt;
            }
            else if (botType == EBotType.INSIGHT_FACE)
            {
                return prompt;
            }

            string paramStr = "";
            var paramMatcher = Regex.Match(prompt, "\\x20+--[a-z]+.*$", RegexOptions.IgnoreCase);
            if (paramMatcher.Success)
            {
                paramStr = paramMatcher.Value;
            }
            string promptWithoutParam = prompt.Substring(0, prompt.Length - paramStr.Length);
            List<string> imageUrls = new List<string>();
            var imageMatcher = Regex.Matches(promptWithoutParam, "https?://[a-z0-9-_:@&?=+,.!/~*'%$]+\\x20+", RegexOptions.IgnoreCase);
            foreach (Match match in imageMatcher)
            {
                imageUrls.Add(match.Value);
            }
            string text = promptWithoutParam;
            foreach (string imageUrl in imageUrls)
            {
                text = text.Replace(imageUrl, "");
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                text = translateService.TranslateToEnglish(text).Trim();
            }
            if (!string.IsNullOrWhiteSpace(paramStr))
            {
                // 当有 --no 参数时, 翻译 --no 参数, 并替换原参数
                // --sref https://mjcdn.googlec.cc/1.jpg --no aa, bb, cc
                var paramNomatcher = Regex.Match(paramStr, "--no\\s+(.*?)(?=--|$)");
                if (paramNomatcher.Success)
                {
                    string paramNoStr = paramNomatcher.Groups[1].Value.Trim();
                    string paramNoStrEn = translateService.TranslateToEnglish(paramNoStr).Trim();

                    // 提取 --no 之前的参数
                    paramStr = paramStr.Substring(0, paramNomatcher.Index);

                    // 替换 --no 参数
                    paramStr = paramStr + paramNomatcher.Result("--no " + paramNoStrEn + " ");
                }
            }
            return string.Concat(imageUrls) + text + paramStr;
        }

        /// <summary>
        /// 违规词缓存
        /// </summary>
        /// <returns></returns>
        public Dictionary<string, HashSet<string>> GetBannedWordsCache()
        {
            return RedisHelper.Instance.GetOrCreate(BannedWord.CacheKey, () =>
            {
                var list = _freeSql.Select<BannedWord>().Where(c => c.Enable).ToList();

                var dict = new Dictionary<string, HashSet<string>>();
                foreach (var item in list)
                {
                    var keywords = item.Keywords?.Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim()).Distinct().ToList() ?? [];

                    dict[item.Id] = new HashSet<string>(keywords);
                }

                return dict;
            }, TimeSpan.FromMinutes(30));
        }

        /// <summary>
        /// 验证违规词
        /// </summary>
        /// <param name="promptEn"></param>
        /// <exception cref="BannedPromptException"></exception>
        public string CheckBanned(string promptEn)
        {
            // 如果开启了自动清除用户违规词，则通过正则替换忽略违词，并忽略大小写
            var setting = GlobalConfiguration.Setting;
            if (setting.EnableAutoClearUserBannedWords)
            {
                var dic = GetBannedWordsCache();
                var finalPromptEn = promptEn;
                foreach (var item in dic)
                {
                    foreach (string word in item.Value)
                    {
                        var regex = new Regex($"\\b{Regex.Escape(word)}\\b", RegexOptions.IgnoreCase);
                        finalPromptEn = regex.Replace(finalPromptEn, "");
                    }
                }
                // 去除多余的空格
                finalPromptEn = Regex.Replace(finalPromptEn, @"\s+", " ").Trim();
                return finalPromptEn;
            }
            else
            {
                var dic = GetBannedWordsCache();
                var finalPromptEn = promptEn.ToLower(CultureInfo.InvariantCulture);
                foreach (var item in dic)
                {
                    foreach (string word in item.Value)
                    {
                        var regex = new Regex($"\\b{Regex.Escape(word)}\\b", RegexOptions.IgnoreCase);
                        var match = regex.Match(finalPromptEn);
                        if (match.Success)
                        {
                            int index = finalPromptEn.IndexOf(word, StringComparison.OrdinalIgnoreCase);
                            throw new BannedPromptException(promptEn.Substring(index, word.Length));
                        }
                    }
                }

                return promptEn;
            }
        }

        /// <summary>
        /// 更新 Redis 队列任务进度
        /// </summary>
        /// <param name="queue"></param>
        /// <returns></returns>
        public async Task RedisQueueUpdateProgress(TaskInfoQueue queue)
        {
            var info = queue?.Info;

            if (info == null || string.IsNullOrWhiteSpace(info?.Id))
            {
                Log.Error("任务信息无效，跳过处理。 {@0}", queue);
                return;
            }

            // 任务是否因悠船 relax 异常使用被转交其他账号重试
            var retriedToOtherInstance = false;

            try
            {
                // 开始
                Log.Information("开始处理任务。 {@0} - {@1} - {@2}", info.Id, info.InstanceId, info.Status);

                // 同一个任务锁
                using var infoLock = RedisHelper.Instance.Lock($"UpdateProgress:{info.Id}", 15);
                if (infoLock == null)
                {
                    // 从队列取出后，但是没有消费，可能会造成任务 NOT_START
                    Log.Warning("获取任务锁失败，跳过处理。 {@0} - {@1} - {@2}", info.Id, info.InstanceId, info.Status);
                    return;
                }

                // 重新获取 info
                var oldId = info.Id;

                info = _freeSql.Get<TaskInfo>(info.Id);
                if (info == null)
                {
                    Log.Warning("任务不存在，跳过处理。 {@0}", oldId);
                    return;
                }

                // 如果任务完成
                if (info.IsCompleted)
                {
                    Log.Information("任务已完成，跳过处理。 {@0} - {@1} - {@2}", info.Id, info.InstanceId, info.Status);
                    return;
                }

                _runningTasks.TryAdd(info.Id, info);
                GlobalRunningTasks.TryAdd(info.Id, info);

                // 判断当前实例是否可用
                if (!IsAlive)
                {
                    info.Fail("实例不可用");
                    SaveAndNotify(info);
                    return;
                }

                // 违规词测试任务：跳过本地违规词检查，确保测试结果来自上游
                var isBannedWordTest = !string.IsNullOrWhiteSpace(
                    info.GetProperty<string>(Constants.TASK_PROPERTY_BANNED_WORD_TEST_ID, default));

                if (!string.IsNullOrWhiteSpace(info.Prompt))
                {
                    try
                    {
                        // 验证默认提示词
                        info.Prompt = isBannedWordTest ? info.Prompt : CheckBanned(info.Prompt);

                        // 如果没有英文，则设置英文
                        if (string.IsNullOrWhiteSpace(info.PromptEn))
                        {
                            info.PromptEn = info.Prompt;
                        }
                    }
                    catch (BannedPromptException ex)
                    {
                        Log.Warning(ex, "可能包含敏感词");

                        info.Fail("可能包含敏感词");
                        SaveAndNotify(info);
                        return;
                    }
                }

                // 再次验证英文
                if (!string.IsNullOrWhiteSpace(info.PromptEn))
                {
                    try
                    {
                        // 翻译
                        info.PromptEn = TranslatePrompt(info.PromptEn, info.RealBotType ?? info.BotType);

                        // 验证（违规词测试任务跳过本地词库检查）
                        info.PromptEn = isBannedWordTest ? info.PromptEn : CheckBanned(info.PromptEn);
                    }
                    catch (BannedPromptException ex)
                    {
                        Log.Warning(ex, "可能包含敏感词");

                        info.Fail("可能包含敏感词");
                        SaveAndNotify(info);
                        return;
                    }
                }

                if (info.Status == TaskStatus.NOT_START || (info.Status == TaskStatus.MODAL && queue.Function == TaskInfoQueueFunction.MODAL))
                {
                    // 判断提交时间是否大于超时 * 最大队列数
                    var subTime = DateTimeOffset.FromUnixTimeMilliseconds(info.SubmitTime.Value).ToLocalTime();
                    if ((DateTime.Now - subTime).TotalMinutes > Account.TimeoutMinutes * 12)
                    {
                        info.Fail("任务提交超时");
                        SaveAndNotify(info);
                        return;
                    }

                    // 刷新作业需要特殊处理，一般是重启服务器恢复的作业
                    if (info.Status == TaskStatus.NOT_START && queue.Function == TaskInfoQueueFunction.REFRESH)
                    {
                        // 如果是 imagine 任务
                        if (info.Action == TaskAction.IMAGINE)
                        {
                            queue.Function = TaskInfoQueueFunction.SUBMIT;
                        }
                        else if (info.Action == TaskAction.BLEND)
                        {
                            queue.Function = TaskInfoQueueFunction.BLEND;
                        }
                        else if (info.Action == TaskAction.DESCRIBE)
                        {
                            queue.Function = TaskInfoQueueFunction.DESCRIBE;
                        }
                        else if (info.Action == TaskAction.EDIT)
                        {
                            queue.Function = TaskInfoQueueFunction.EDIT;
                        }
                        else if (info.Action == TaskAction.RETEXTURE)
                        {
                            queue.Function = TaskInfoQueueFunction.RETEXTURE;
                        }
                        else if (info.Action == TaskAction.VIDEO)
                        {
                            queue.Function = TaskInfoQueueFunction.VIDEO;
                        }
                        else
                        {
                            // 其他暂不处理，因为没参数
                        }
                    }

                    switch (queue.Function)
                    {
                        case TaskInfoQueueFunction.SUBMIT:
                            {
                                // 异步垫图：提交前完成上传/URL 转换
                                var prepareResult = await PrepareStagedImagineInputsAsync(info, _longToken.Token);
                                if (prepareResult?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prepareResult?.Description ?? "垫图处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                // 绘画任务未提交
                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitTaskAsync(info, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }
                                else
                                {
                                    var result = await ImagineAsync(info, info.PromptEn, info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default));
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }

                                if (!info.IsCompleted)
                                {
                                    info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                    info.Status = TaskStatus.SUBMITTED;
                                    info.Progress = "0%";
                                }

                                SaveAndNotify(info);
                            }
                            break;

                        case TaskInfoQueueFunction.ACTION:
                            // 变化任务未提交
                            {
                                var prep = await PrepareStagedVideoInputsAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "图片处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitActionAsync(info, queue.ActionParam.Dto, queue.ActionParam.TargetTask, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }
                                else
                                {
                                    var result = await ActionAsync(queue.ActionParam.MessageId,
                                        queue.ActionParam.CustomId,
                                        queue.ActionParam.MessageFlags,
                                        queue.ActionParam.Nonce, info);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }

                                if (!info.IsCompleted)
                                {
                                    info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                    info.Status = TaskStatus.SUBMITTED;
                                    info.Progress = "0%";
                                }

                                SaveAndNotify(info);
                            }
                            break;

                        case TaskInfoQueueFunction.REFRESH:
                            {
                            }
                            break;

                        case TaskInfoQueueFunction.MODAL:
                            {
                                // 弹窗任务未提交
                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitModal(info, queue.ModalParam.TargetTask, queue.ModalParam.Dto);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }
                                else
                                {
                                    var task = info;
                                    var parentTask = _freeSql.Get<TaskInfo>(task.ParentId);
                                    if (parentTask == null)
                                    {
                                        info.Fail("未找到父级任务");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    // 如果当前任务是重新执行，父级任务可能含有 --seed
                                    if (task.Action == TaskAction.IMAGINE || task.Action == TaskAction.BLEND || task.Action == TaskAction.VIDEO)
                                    {
                                        task.PromptEn = await GetPrompt(task.PromptEn, info);
                                    }

                                    var submitAction = queue.ModalParam.Dto;

                                    var customId = task.GetProperty<string>(Constants.TASK_PROPERTY_CUSTOM_ID, default);
                                    var messageFlags = task.GetProperty<string>(Constants.TASK_PROPERTY_FLAGS, default)?.ToInt() ?? 0;
                                    var messageId = task.GetProperty<string>(Constants.TASK_PROPERTY_MESSAGE_ID, default);
                                    var nonce = task.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default);

                                    // 弹窗确认
                                    task.RemixModaling = true;

                                    var res = await ActionAsync(messageId, customId, messageFlags, nonce, task);
                                    if (res?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(res?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    // 等待获取 messageId 和交互消息 id
                                    // 等待最大超时 5min
                                    var sw = new Stopwatch();
                                    sw.Start();
                                    do
                                    {
                                        // 等待 2.5s
                                        await Task.Delay(Random.Shared.Next(2500, 5000));
                                        task = GetRunningTask(task.Id);

                                        if (string.IsNullOrWhiteSpace(task.RemixModalMessageId) || string.IsNullOrWhiteSpace(task.InteractionMetadataId))
                                        {
                                            if (sw.ElapsedMilliseconds > 300000)
                                            {
                                                info.Fail("超时，未找到消息");
                                                SaveAndNotify(info);
                                                return;
                                            }
                                        }
                                    } while (string.IsNullOrWhiteSpace(task.RemixModalMessageId) || string.IsNullOrWhiteSpace(task.InteractionMetadataId));

                                    // 等待 1.2s
                                    await Task.Delay(Random.Shared.Next(1200, 2500));

                                    task.RemixModaling = false;

                                    // 自定义变焦
                                    if (customId.StartsWith("MJ::CustomZoom::"))
                                    {
                                        nonce = SnowFlake.NextId();
                                        task.Nonce = nonce;
                                        task.SetProperty(Constants.TASK_PROPERTY_NONCE, nonce);

                                        var result = await ZoomAsync(task, task.RemixModalMessageId, customId, task.PromptEn, nonce);
                                        if (result?.Code != ReturnCode.SUCCESS)
                                        {
                                            info.Fail(result?.Description ?? "未知错误");
                                            SaveAndNotify(info);
                                            return;
                                        }
                                    }
                                    // 局部重绘
                                    else if (customId.StartsWith("MJ::Inpaint::"))
                                    {
                                        var ifarmeCustomId = task.GetProperty<string>(Constants.TASK_PROPERTY_IFRAME_MODAL_CREATE_CUSTOM_ID, default);
                                        var result = await InpaintAsync(task, ifarmeCustomId, task.PromptEn, submitAction.MaskBase64);
                                        if (result?.Code != ReturnCode.SUCCESS)
                                        {
                                            info.Fail(result?.Description ?? "未知错误");
                                            SaveAndNotify(info);
                                            return;
                                        }
                                    }
                                    // 图生文 -> 文生图
                                    else if (customId.StartsWith("MJ::Job::PicReader::"))
                                    {
                                        nonce = SnowFlake.NextId();
                                        task.Nonce = nonce;
                                        task.SetProperty(Constants.TASK_PROPERTY_NONCE, nonce);

                                        var result = await PicReaderAsync(task, task.RemixModalMessageId, customId, task.PromptEn, nonce, task.RealBotType ?? task.BotType);
                                        if (result?.Code != ReturnCode.SUCCESS)
                                        {
                                            info.Fail(result?.Description ?? "未知错误");
                                            SaveAndNotify(info);
                                            return;
                                        }
                                    }
                                    // prompt shorten -> 生图
                                    else if (customId.StartsWith("MJ::Job::PromptAnalyzer::"))
                                    {
                                        nonce = SnowFlake.NextId();
                                        task.Nonce = nonce;
                                        task.SetProperty(Constants.TASK_PROPERTY_NONCE, nonce);

                                        // MJ::ImagineModal::1265485889606516808
                                        customId = $"MJ::ImagineModal::{messageId}";
                                        var modal = "MJ::ImagineModal::new_prompt";

                                        var result = await RemixAsync(task, task.Action.Value, task.RemixModalMessageId, modal,
                                            customId, task.PromptEn, nonce, task.RealBotType ?? task.BotType);
                                        if (result?.Code != ReturnCode.SUCCESS)
                                        {
                                            info.Fail(result?.Description ?? "未知错误");
                                            SaveAndNotify(info);
                                            return;
                                        }
                                    }
                                    // Remix mode
                                    else if (task.Action == TaskAction.VARIATION || customId.StartsWith("MJ::JOB::reroll") || task.Action == TaskAction.PAN || task.Action == TaskAction.VIDEO)
                                    {
                                        nonce = SnowFlake.NextId();
                                        task.Nonce = nonce;
                                        task.SetProperty(Constants.TASK_PROPERTY_NONCE, nonce);

                                        var action = task.Action;

                                        var prevCustomId = parentTask.GetProperty<string>(Constants.TASK_PROPERTY_REMIX_CUSTOM_ID, default);
                                        var prevModal = parentTask.GetProperty<string>(Constants.TASK_PROPERTY_REMIX_MODAL, default);

                                        var modal = "MJ::RemixModal::new_prompt";
                                        if (customId.StartsWith("MJ::JOB::reroll"))
                                        {
                                            // 如果是首次提交，则使用交互 messageId
                                            if (string.IsNullOrWhiteSpace(prevCustomId))
                                            {
                                                // MJ::ImagineModal::1265485889606516808
                                                customId = $"MJ::ImagineModal::{messageId}";
                                                modal = "MJ::ImagineModal::new_prompt";
                                            }
                                            else
                                            {
                                                modal = prevModal;

                                                if (prevModal.Contains("::PanModal"))
                                                {
                                                    // 如果是 pan, pan 是根据放大图片的 CUSTOM_ID 进行重绘处理
                                                    var cus = parentTask.GetProperty<string>(Constants.TASK_PROPERTY_REMIX_U_CUSTOM_ID, default);
                                                    if (string.IsNullOrWhiteSpace(cus))
                                                    {
                                                        info.Fail("未找到目标图片的 U 操作");
                                                        SaveAndNotify(info);
                                                        return;
                                                    }

                                                    // MJ::JOB::upsample::3::10f78893-eddb-468f-a0fb-55643a94e3b4
                                                    var arr = cus.Split("::");
                                                    var hash = arr[4];
                                                    var i = arr[3];

                                                    var prevArr = prevCustomId.Split("::");
                                                    var convertedString = $"MJ::PanModal::{prevArr[2]}::{hash}::{i}";
                                                    customId = convertedString;

                                                    // 在进行 U 时，记录目标图片的 U 的 customId
                                                    task.SetProperty(Constants.TASK_PROPERTY_REMIX_U_CUSTOM_ID, parentTask?.GetProperty<string>(Constants.TASK_PROPERTY_REMIX_U_CUSTOM_ID, default));
                                                }
                                                else
                                                {
                                                    customId = prevCustomId;
                                                }

                                                task.SetProperty(Constants.TASK_PROPERTY_REMIX_CUSTOM_ID, customId);
                                                task.SetProperty(Constants.TASK_PROPERTY_REMIX_MODAL, modal);
                                            }
                                        }
                                        else if (action == TaskAction.VARIATION)
                                        {
                                            var suffix = "0";

                                            // 如果全局开启了高变化，则高变化
                                            if ((task.RealBotType ?? task.BotType) == EBotType.MID_JOURNEY)
                                            {
                                                if (Account.Buttons.Any(x => x.CustomId == "MJ::Settings::HighVariabilityMode::1" && x.Style == 3))
                                                {
                                                    suffix = "1";
                                                }
                                            }
                                            else
                                            {
                                                if (Account.NijiButtons.Any(x => x.CustomId == "MJ::Settings::HighVariabilityMode::1" && x.Style == 3))
                                                {
                                                    suffix = "1";
                                                }
                                            }

                                            // 低变化
                                            if (customId.Contains("low_variation"))
                                            {
                                                suffix = "0";
                                            }
                                            // 如果是高变化
                                            else if (customId.Contains("high_variation"))
                                            {
                                                suffix = "1";
                                            }

                                            var parts = customId.Split("::");
                                            var convertedString = $"MJ::RemixModal::{parts[4]}::{parts[3]}::{suffix}";
                                            customId = convertedString;

                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_CUSTOM_ID, customId);
                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_MODAL, modal);
                                        }
                                        else if (action == TaskAction.PAN)
                                        {
                                            modal = "MJ::PanModal::prompt";

                                            // MJ::JOB::pan_left::1::f58e98cb-e76b-4ffa-9ed2-74f0c3fefa5c::SOLO
                                            // to
                                            // MJ::PanModal::left::f58e98cb-e76b-4ffa-9ed2-74f0c3fefa5c::1

                                            var parts = customId.Split("::");
                                            var convertedString = $"MJ::PanModal::{parts[2].Split('_')[1]}::{parts[4]}::{parts[3]}";
                                            customId = convertedString;

                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_CUSTOM_ID, customId);
                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_MODAL, modal);

                                            // 在进行 U 时，记录目标图片的 U 的 customId
                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_U_CUSTOM_ID, parentTask?.GetProperty<string>(Constants.TASK_PROPERTY_REMIX_U_CUSTOM_ID, default));
                                        }
                                        // 视频/视频拓展
                                        else if (action == TaskAction.VIDEO)
                                        {
                                            modal = "MJ::AnimateModal::prompt";
                                            var parts = customId.Split("::");
                                            var low = "low";
                                            if (!customId.Contains("low"))
                                            {
                                                low = "high";
                                            }

                                            // TODO 扩展以 1 结尾
                                            var extend = "0";
                                            if (customId.Contains("extend"))
                                            {
                                                extend = "1";
                                            }

                                            // TODO {parts[3]} 应该是 index 1-4

                                            var convertedString = $"MJ::AnimateModal::{parts[4]}::{parts[3]}::{low}::{extend}";
                                            customId = convertedString;
                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_CUSTOM_ID, customId);
                                            task.SetProperty(Constants.TASK_PROPERTY_REMIX_MODAL, modal);
                                        }
                                        else
                                        {
                                            info.Fail("未知操作");
                                            SaveAndNotify(info);
                                            return;
                                        }

                                        var result = await RemixAsync(task, task.Action.Value, task.RemixModalMessageId, modal,
                                            customId, task.PromptEn, nonce, task.RealBotType ?? task.BotType);
                                        if (result?.Code != ReturnCode.SUCCESS)
                                        {
                                            info.Fail(result?.Description ?? "未知错误");
                                            SaveAndNotify(info);
                                            return;
                                        }
                                    }
                                    else
                                    {
                                        info.Fail("不支持的操作");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }

                                if (!info.IsCompleted)
                                {
                                    info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                    info.Status = TaskStatus.SUBMITTED;
                                    info.Progress = "0%";
                                }

                                SaveAndNotify(info);
                            }
                            break;

                        case TaskInfoQueueFunction.DESCRIBE:
                            {
                                var prep = await PrepareStagedImagineInputsAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "垫图处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    await YmTaskService.Describe(info);

                                    if (info.Buttons.Count > 0)
                                    {
                                        await info.SuccessAsync();
                                    }
                                    else if (info.Status != TaskStatus.FAILURE)
                                    {
                                        info.Fail("操作失败，请稍后重试");
                                    }

                                    SaveAndNotify(info);

                                    return;
                                }
                                else
                                {
                                    var result = await DescribeByLinkAsync(info.ImageUrl.ToGlobalCdn(),
                                        info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default),
                                        info.RealBotType ?? info.BotType);

                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                            }
                            break;

                        case TaskInfoQueueFunction.SHORTEN:
                            {
                                if (info.IsPartner || info.IsOfficial)
                                {
                                }
                                else
                                {
                                    var result = await ShortenAsync(info, info.PromptEn,
                                        info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default),
                                        info.RealBotType ?? info.BotType);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                            }
                            break;

                        case TaskInfoQueueFunction.BLEND:
                            {
                                var prep = await PrepareStagedImagineInputsAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "垫图处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitTaskAsync(info, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }
                                }
                                else
                                {
                                    // 调整混图方式，使用 IMAGINE
                                    var result = await ImagineAsync(info, info.PromptEn,
                                        info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default));
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    //var result = await BlendAsync(
                                    //    queue.BlendParam.FinalFileNames,
                                    //    queue.BlendParam.Dimensions,
                                    //    info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default),
                                    //    info.RealBotType ?? info.BotType);
                                    //if (result?.Code != ReturnCode.SUCCESS)
                                    //{
                                    //    info.Fail(result?.Description ?? "未知错误");
                                    //    SaveAndNotify(info);
                                    //    return;
                                    //}
                                }

                                if (!info.IsCompleted)
                                {
                                    info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                    info.Status = TaskStatus.SUBMITTED;
                                    info.Progress = "0%";
                                }

                                SaveAndNotify(info);
                            }
                            break;

                        case TaskInfoQueueFunction.EDIT:
                            {
                                var prep = await PrepareStagedBaseImageAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "图片处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitTaskAsync(info, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                                else
                                {
                                }
                            }
                            break;

                        case TaskInfoQueueFunction.RETEXTURE:
                            {
                                var prep = await PrepareStagedBaseImageAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "图片处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitTaskAsync(info, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                                else
                                {
                                }
                            }
                            break;

                        case TaskInfoQueueFunction.VIDEO:
                            {
                                var prep = await PrepareStagedVideoInputsAsync(info, _longToken.Token);
                                if (prep?.Code != ReturnCode.SUCCESS)
                                {
                                    info.Fail(prep?.Description ?? "图片处理失败，请稍后重试");
                                    SaveAndNotify(info);
                                    return;
                                }

                                if (info.IsPartner || info.IsOfficial)
                                {
                                    var result = await YmTaskService.SubmitTaskAsync(info, this);
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                                else
                                {
                                    var result = await ImagineAsync(info, info.PromptEn,
                                        info.GetProperty<string>(Constants.TASK_PROPERTY_NONCE, default));
                                    if (result?.Code != ReturnCode.SUCCESS)
                                    {
                                        info.Fail(result?.Description ?? "未知错误");
                                        SaveAndNotify(info);
                                        return;
                                    }

                                    if (!info.IsCompleted)
                                    {
                                        info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                                        info.Status = TaskStatus.SUBMITTED;
                                        info.Progress = "0%";
                                    }

                                    SaveAndNotify(info);
                                }
                            }
                            break;

                        default:
                            break;
                    }
                }

                // 超时处理
                var timeoutMin = Account.TimeoutMinutes;
                if (info.StartTime == null || info.StartTime == 0)
                {
                    info.StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                }

                // 转本地时间
                var startTime = DateTimeOffset.FromUnixTimeMilliseconds(info.StartTime.Value).ToLocalTime();

                if (info.Status == TaskStatus.SUBMITTED || info.Status == TaskStatus.IN_PROGRESS)
                {
                    while (info.Status == TaskStatus.SUBMITTED || info.Status == TaskStatus.IN_PROGRESS)
                    {
                        // 悠船/官方
                        if (info.IsPartner || info.IsOfficial)
                        {
                            await _ymTaskService.UpdateStatus(info, Account);
                        }

                        SaveAndNotify(info);

                        if ((DateTime.Now - startTime).TotalMinutes > timeoutMin)
                        {
                            info.Fail($"执行超时 {timeoutMin} 分钟");
                            SaveAndNotify(info);
                            return;
                        }

                        await Task.Delay(3000);
                    }

                    // 任务完成后，自动读消息
                    try
                    {
                        // 成功才都消息
                        if (info.Status == TaskStatus.SUCCESS && !info.IsPartner && !info.IsOfficial)
                        {
                            var res = await ReadMessageAsync(info.MessageId);
                            if (res.Code == ReturnCode.SUCCESS)
                            {
                                _logger.Debug("自动读消息成功 {@0} - {@1}", info.InstanceId, info.Id);
                            }
                            else
                            {
                                _logger.Warning("自动读消息失败 {@0} - {@1}", info.InstanceId, info.Id);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "自动读消息异常 {@0} - {@1}", info.InstanceId, info.Id);
                    }
                }

                // 任务执行完成
                _logger.Information("任务执行结束 {@0} - {@1} - {@2}", info.Id, info.InstanceId, info.Status);
            }
            catch (Exception ex)
            {
                // 悠船上游以 relax 异常使用拒绝当前账号时，开启悠船失败自动重试则切换其他悠船账号重新入队
                if (ex is YouChuanRelaxAbnormalException && await TryRetryYouChuanRelaxAsync(info, queue))
                {
                    retriedToOtherInstance = true;
                    return;
                }

                _logger.Error(ex, "更新任务进度异常 {@0} - {@1}", info.Id, info.InstanceId);

                info.Fail("服务异常，请稍后重试");

                SaveAndNotify(info);
            }
            finally
            {
                try
                {
                    // 已转交其他账号重试的任务由新实例负责计数，旧实例不再记录
                    if (!retriedToOtherInstance && info.Status == TaskStatus.SUCCESS)
                    {
                        // 图生文
                        if (info.Action == TaskAction.DESCRIBE)
                        {
                            // 悠船开启“返回 4 组词”后一次任务会并行调用多次上游接口，需按实际成功次数累计每日额度；
                            // 其它路径未写入该属性，默认 1 次，与改造前一致。
                            var describeCallCount = info.GetProperty(Constants.TASK_PROPERTY_DESCRIBE_CALL_COUNT, 1);
                            CounterHelper.DescribeIncrement(Account, describeCallCount);
                        }
                        // 记录今日 relax / fast 次数
                        else if (info.Action != TaskAction.UPSCALE)
                        {
                            if (info.Mode == GenerationSpeedMode.RELAX)
                            {
                                // 只有悠船慢速计数
                                if (info.IsPartnerRelax)
                                {
                                    // 记录慢速使用次数
                                    var value = 1;
                                    if (info.Action == TaskAction.VIDEO)
                                    {
                                        var bs = info.GetVideoBatchSize();
                                        value *= bs * 2;
                                    }
                                    var count = CounterHelper.YouchuanRelaxIncrement(Account, value);
                                    var relaxAvailable = Math.Max(0, Account.YouChuanRelaxDailyLimit - count);
                                    Log.Information("悠船慢速任务完成，扣减 relax 次数: TaskId={@0}, InstanceId={@1}, 扣除={@2}, 预估慢速剩余次数={@3}, 今日慢速计数={@4}",
                                        info.Id, info.InstanceId, value, relaxAvailable, count);
                                }
                            }
                            else
                            {
                                // 今日总成功绘图
                                var totalCount = CounterHelper.GetAccountTodaySuccessTotalCount(Account.ChannelId);

                                var value = 1;
                                if (info.Mode == GenerationSpeedMode.TURBO)
                                {
                                    value *= 2;
                                }
                                if (info.Action == TaskAction.VIDEO)
                                {
                                    var bs = info.GetVideoBatchSize();
                                    value *= bs * 2;
                                }

                                // 扣减快速
                                var currentCount = CounterHelper.FastTaskAvailableDecrementCount(Account.ChannelId, value);
                                var fastAvailable = Math.Max(0, currentCount);

                                Log.Information("任务完成，扣减 fast 次数: TaskId={@0}, InstanceId={@1}, 扣除={@2}, 预估快速剩余次数={@3}, 今日总绘图计数={@4}",
                                    info.Id, info.InstanceId, value, fastAvailable, totalCount);

                                // FAST 消耗时尝试同步信息
                                await CounterHelper.FastUsedTrySyncInfo(Account.ChannelId, fastAvailable, async () =>
                                {
                                    // 开启自动同步才强制刷新快速剩余次数
                                    if (GlobalConfiguration.Setting.EnableAutoSyncInfoSetting)
                                    {
                                        await SyncInfoSetting(true);
                                    }
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "记录 relax/fast 次数异常 {@0} - {@1}", info.Id, info.InstanceId);
                }

                if (!retriedToOtherInstance && (info.IsPartner || info.IsOfficial))
                {
                    _ymTaskService?.TryRemoveFromPollQueue(info.Id);
                }

                _runningTasks.TryRemove(info.Id, out _);
                if (!retriedToOtherInstance)
                {
                    // 已转交其他账号重试的任务由新实例重新登记全局运行态，旧实例不能误删新实例的登记
                    GlobalRunningTasks.TryRemove(info.Id, out _);

                    // 如果任务执行结束，仍然处于未开始状态
                    if (!info.IsCompleted)
                    {
                        _logger.Error("警告：未知错误，任务执行结束仍未完成 {@0} - {@1} - {@2}", info.Id, info.InstanceId, info.Status);
                    }

                    SaveAndNotify(info);
                }
            }
        }

        /// <summary>
        /// 悠船上游以 relax 异常使用拒绝当前账号时，按设置自动切换其他悠船账号重试任务。
        /// 仅在开启「悠船失败自动重试」、任务尚未提交、仍有未尝试过的可用悠船账号时执行；
        /// 成功转交后返回 true，由调用方跳过失败处理，并避免旧实例清理新实例的运行态。
        /// </summary>
        /// <param name="info">当前正在处理的任务信息（数据库最新记录）。</param>
        /// <param name="queue">当前出队的队列任务参数，重试时复用并把 Info 替换为最新任务信息。</param>
        /// <returns>是否已成功将任务转交到其他悠船账号重试。</returns>
        private async Task<bool> TryRetryYouChuanRelaxAsync(TaskInfo info, TaskInfoQueue queue)
        {
            try
            {
                var setting = GlobalConfiguration.Setting;
                if (setting?.EnableYouChuanRetry != true)
                {
                    return false;
                }

                // 仅当前账号为悠船且任务仍处于未提交状态时才可换号重试；
                // 已进入已提交/处理中状态的任务换号可能导致上游重复提交
                var isPendingSubmit = info.Status == TaskStatus.NOT_START
                    || (info.Status == TaskStatus.MODAL && queue.Function == TaskInfoQueueFunction.MODAL);
                if (!info.IsPartner || !Account.IsYouChuan || info.IsCompleted || !isPendingSubmit || _accountService == null)
                {
                    return false;
                }

                // 已尝试过的账号实例 ID 列表（逗号分隔），用于换号去重与限制最大重试次数
                var triedInstanceIds = (info.GetProperty<string>(Constants.TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES, null) ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                var currentInstanceId = string.IsNullOrWhiteSpace(info.InstanceId) ? ChannelId : info.InstanceId;
                if (!triedInstanceIds.Contains(currentInstanceId))
                {
                    triedInstanceIds.Add(currentInstanceId);
                }

                if (triedInstanceIds.Count >= YouChuanRelaxRetryMaxAccounts)
                {
                    _logger.Warning("悠船 relax 异常使用自动重试已达最大账号数 {Max}，任务 {TaskId} 不再重试，已尝试账号：{Instances}",
                        YouChuanRelaxRetryMaxAccounts, info.Id, triedInstanceIds);
                    return false;
                }

                // 选号过滤条件与 TaskService.GetInstanceByTask 的悠船跨账号逻辑保持一致：
                // 清除指定实例、沿用账号过滤与请求速度约束，并排除已尝试过的账号
                var requestMode = info.RequestMode;
                var filter = info.AccountFilter ?? new AccountFilter();
                filter.InstanceId = null;
                filter.Modes ??= [];
                if (requestMode != null)
                {
                    filter.Modes = [requestMode.Value];
                }

                var isActionTask = queue.Function == TaskInfoQueueFunction.ACTION || queue.Function == TaskInfoQueueFunction.MODAL;
                var (retryInstance, retryMode) = _accountService.ChooseInstance(
                    accountFilter: filter,
                    isNewTask: !isActionTask,
                    botType: info.RealBotType ?? info.BotType,
                    blend: queue.Function == TaskInfoQueueFunction.BLEND,
                    describe: queue.Function == TaskInfoQueueFunction.DESCRIBE,
                    shorten: queue.Function == TaskInfoQueueFunction.SHORTEN,
                    isVideo: info.Action == TaskAction.VIDEO || queue.Function == TaskInfoQueueFunction.VIDEO,
                    isHdVideo: info.IsHdVideo,
                    isYouChuan: true,
                    isUpscale: info.Action == TaskAction.UPSCALE,
                    notInstanceIds: triedInstanceIds,
                    isActionTask: isActionTask,
                    strictMode: requestMode != null);

                if (retryInstance == null)
                {
                    _logger.Warning("悠船 relax 异常使用自动重试未找到其他可用账号，任务 {TaskId}，已尝试账号：{Instances}",
                        info.Id, triedInstanceIds);
                    return false;
                }

                // 更新任务归属账号、速度模式与已尝试账号记录；
                // 速度优先级：账号固定速度 > 请求速度 > 选号结果 > 兜底 FAST，与 TaskService.GetInstanceByTask 一致
                var previousAccountFilter = info.AccountFilter;
                var previousInstanceId = info.InstanceId;
                var previousMode = info.Mode;
                var previousInstanceProperty = info.GetProperty<string>(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, null);
                var previousTriedProperty = info.GetProperty<string>(Constants.TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES, null);

                info.AccountFilter = filter;
                info.InstanceId = retryInstance.ChannelId;
                info.SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, retryInstance.ChannelId);
                info.Mode = retryInstance.Account.Mode ?? requestMode ?? retryMode ?? GenerationSpeedMode.FAST;
                info.SetProperty(Constants.TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES, string.Join(",", triedInstanceIds));

                // 先移除旧实例登记的全局运行态，保证新实例处理任务时能重新登记
                GlobalRunningTasks.TryRemove(info.Id, out _);

                // 复用原队列参数（Function/ActionParam/ModalParam 等）重新入队，由目标账号实例重新提交
                queue.Info = info;

                var enqueueResult = await retryInstance.RedisEnqueue(queue);
                if (enqueueResult?.Code != ReturnCode.SUCCESS && enqueueResult?.Code != ReturnCode.IN_QUEUE)
                {
                    // 入队失败时恢复任务原有归属与字段，避免失败记录挂到未实际尝试的账号上
                    info.AccountFilter = previousAccountFilter;
                    info.InstanceId = previousInstanceId;
                    info.Mode = previousMode;
                    if (previousInstanceProperty == null)
                    {
                        info.Properties.Remove(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID);
                    }
                    else
                    {
                        info.SetProperty(Constants.TASK_PROPERTY_DISCORD_INSTANCE_ID, previousInstanceProperty);
                    }
                    if (previousTriedProperty == null)
                    {
                        info.Properties.Remove(Constants.TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES);
                    }
                    else
                    {
                        info.SetProperty(Constants.TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES, previousTriedProperty);
                    }

                    _logger.Warning("悠船 relax 异常使用自动重试入队失败，任务 {TaskId}，目标账号 {InstanceId}，原因：{Description}",
                        info.Id, retryInstance.ChannelId, enqueueResult?.Description);
                    return false;
                }

                _logger.Warning("悠船 relax 异常使用，任务 {TaskId} 已自动切换账号重试：{OldInstanceId} -> {NewInstanceId}，已尝试账号数：{TriedCount}",
                    info.Id, currentInstanceId, retryInstance.ChannelId, triedInstanceIds.Count);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "悠船 relax 异常使用自动重试处理异常，任务 {TaskId}", info?.Id);
                return false;
            }
        }

        /// <summary>
        /// 保存并通知任务状态变化。
        /// </summary>
        /// <param name="task">任务信息</param>
        private void SaveAndNotify(TaskInfo task)
        {
            try
            {
                if (task == null)
                {
                    return;
                }

                // 输出链接替换规则（进度中、完成时）
                task.ApplyOutputLinkReplaceRules();

                _freeSql.Save(task);
                _notifyService.NotifyTaskChange(task);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "作业通知执行异常 {@0}", task.Id);
            }
        }

        /// <summary>
        /// 准备异步暂存的 imagine 垫图：上传图片、写入提示词并清理 Redis。
        /// 已准备完成的任务直接跳过；数据缺失/过期时明确失败，不提交上游。
        /// </summary>
        public async Task<Message> PrepareStagedImagineInputsAsync(TaskInfo info, CancellationToken cancellationToken = default)
        {
            if (info == null)
            {
                return Message.Success();
            }

            if (ImagineInputRef.IsPrepared(info))
            {
                return Message.Success();
            }

            // 以是否写入暂存引用为准，避免布尔属性反序列化差异导致跳过准备
            if (!ImagineInputRef.NeedsPrepare(info))
            {
                return Message.Success();
            }

            var inputsValue = info.GetProperty(Constants.TASK_PROPERTY_IMAGINE_INPUTS);
            var refs = ImagineInputRef.Parse(inputsValue);
            if (refs.Count == 0)
            {
                Log.Warning("异步垫图元数据缺失: TaskId={TaskId}", info.Id);
                return Message.Of(ReturnCode.FAILURE, "垫图数据已过期，请重新提交");
            }

            // 转换时读取当前配置；管理员调整后，尚未准备的排队任务会立即使用新配置
            var prepareSetting = GlobalConfiguration.Setting ?? new Setting();

            return await ImagineInputPreparer.PrepareAsync(
                info,
                refs,
                prepareSetting,
                key => RedisHelper.Instance.Get<byte[]>(key),
                (dataUrl, fileName) => UploadStagedImagineInputWithLimitAsync(info, dataUrl, fileName, cancellationToken),
                task => { _freeSql.Save(task); },
                toDelete => DeleteStagedImagineInputs(info, toDelete),
                (inputRef, dataUrl, webp, elapsed) => Log.Information(
                    "异步垫图准备完成: TaskId={TaskId}, Index={Index}, MimeType={MimeType}, Size={Size}, Webp={Webp}, Elapsed={Elapsed}ms",
                    info.Id, inputRef.Index, inputRef.MimeType, inputRef.Size, webp, elapsed),
                ex => Log.Error(ex, "异步垫图准备异常: TaskId={TaskId}", info.Id),
                ImaginePrepareLimits.Cpu,
                cancellationToken);
        }

        /// <summary>
        /// 准备编辑/转绘的基础图片：base64 暂存由工作线程上传，悠船外部链接在后台转换。
        /// </summary>
        public async Task<Message> PrepareStagedBaseImageAsync(TaskInfo info, CancellationToken cancellationToken = default)
        {
            if (info == null || ImagineInputRef.IsPrepared(info))
            {
                return Message.Success();
            }

            var refs = ImagineInputRef.Parse(info.GetProperty(Constants.TASK_PROPERTY_IMAGINE_INPUTS));
            if (refs.Count == 0 && string.IsNullOrWhiteSpace(info.BaseImageUrl))
            {
                Log.Warning("编辑任务图片参数缺失: TaskId={TaskId}", info.Id);
                return Message.Of(ReturnCode.FAILURE, "图片参数错误，请重新提交");
            }

            var prepareSetting = GlobalConfiguration.Setting ?? new Setting();

            if (refs.Count > 0)
            {
                return await ImagineInputPreparer.PrepareAsync(
                    info,
                    refs,
                    prepareSetting,
                    key => RedisHelper.Instance.Get<byte[]>(key),
                    (dataUrl, fileName) => UploadStagedImagineInputWithLimitAsync(info, dataUrl, fileName, cancellationToken),
                    task => { _freeSql.Save(task); },
                    toDelete => DeleteStagedImagineInputs(info, toDelete),
                    (inputRef, dataUrl, webp, elapsed) => Log.Information(
                        "异步编辑图片准备完成: TaskId={TaskId}, Index={Index}, MimeType={MimeType}, Size={Size}, Webp={Webp}, Elapsed={Elapsed}ms",
                        info.Id, inputRef.Index, inputRef.MimeType, inputRef.Size, webp, elapsed),
                    ex => Log.Error(ex, "异步编辑图片准备异常: TaskId={TaskId}", info.Id),
                    ImaginePrepareLimits.Cpu,
                    cancellationToken);
            }

            // URL-only：仅悠船需要把外部链接转换成悠船链接
            var url = info.BaseImageUrl;
            // 命中输入链接白名单：保留原链接，不抓取、不上传悠船 CDN
            if (!prepareSetting.IsPromptLinkWhitelisted(url)
                && Account.IsYouChuan
                && prepareSetting.EnableYouChuanPromptLink
                && !url.Contains("youchuan", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var res = await FetchPrepareFileAsync(url, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (res.Success && !string.IsNullOrWhiteSpace(res.Url))
                    {
                        url = res.Url;
                    }
                    else if (res.Success && res.FileBytes?.Length > 0)
                    {
                        var dataUrl = new DataUrl(res.ContentType, res.FileBytes);
                        var fileName = await PrepareImageFileAsync(dataUrl, prepareSetting, cancellationToken);

                        var uploadResult = await UploadStagedImagineInputWithLimitAsync(info, dataUrl, fileName, cancellationToken);
                        if (uploadResult?.Code != ReturnCode.SUCCESS || string.IsNullOrWhiteSpace(uploadResult.Description))
                        {
                            return Message.Of(ReturnCode.FAILURE, "图片上传失败，请稍后重试");
                        }

                        url = uploadResult.Description;
                    }
                    else
                    {
                        Log.Warning("编辑任务链接转换失败，保留原始链接: TaskId={TaskId}, Msg={Msg}", info.Id, res?.Msg);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "编辑任务链接转换异常，保留原始链接: TaskId={TaskId}", info.Id);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            info.BaseImageUrl = url;

            if (info.Action == TaskAction.RETEXTURE)
            {
                ImagineInputPreparer.AppendDepthReference(info, url);
            }

            info.SetProperty(Constants.TASK_PROPERTY_IMAGINE_PREPARED, true);
            // URL-only 输入不写入已准备链接，保留 GetPrompt 原有的云存储/悠船链接转换行为
            info.SetProperty(Constants.TASK_PROPERTY_IMAGINE_PREPARED_URLS, new List<string>().ToJson());
            info.SetProperty(Constants.TASK_PROPERTY_IMAGINE_NEED_PREPARE, false);
            info.RemoveProperty(Constants.TASK_PROPERTY_IMAGINE_INPUTS);
            _freeSql.Save(info);

            return Message.Success();
        }

        /// <summary>
        /// 准备视频首帧/尾帧：base64 由工作线程上传，URL 在悠船链接转换开启时后台转换。
        /// </summary>
        public async Task<Message> PrepareStagedVideoInputsAsync(TaskInfo info, CancellationToken cancellationToken = default)
        {
            if (info == null || ImagineInputRef.IsPrepared(info))
            {
                return Message.Success();
            }

            var refs = ImagineInputRef.Parse(info.GetProperty(Constants.TASK_PROPERTY_IMAGINE_INPUTS));
            if (refs.Count == 0)
            {
                if (VideoInputPreparer.HasPendingInputs(info))
                {
                    Log.Warning("视频图片元数据缺失: TaskId={TaskId}", info.Id);
                    return Message.Of(ReturnCode.FAILURE, "视频图片数据已过期，请重新提交");
                }

                return Message.Success();
            }

            var prepareSetting = GlobalConfiguration.Setting ?? new Setting();

            return await VideoInputPreparer.PrepareAsync(
                info,
                refs,
                prepareSetting,
                key => RedisHelper.Instance.Get<byte[]>(key),
                (dataUrl, fileName) => UploadStagedImagineInputWithLimitAsync(info, dataUrl, fileName, cancellationToken),
                url => ResolveVideoInputUrlAsync(info, url, cancellationToken),
                task => { _freeSql.Save(task); },
                toDelete => DeleteStagedImagineInputs(info, toDelete),
                (inputRef, dataUrl, webp, elapsed) => Log.Information(
                    "异步视频图片准备完成: TaskId={TaskId}, Index={Index}, MimeType={MimeType}, Size={Size}, Webp={Webp}, Elapsed={Elapsed}ms",
                    info.Id, inputRef.Index, inputRef.MimeType, inputRef.Size, webp, elapsed),
                ex => Log.Error(ex, "异步视频图片准备异常: TaskId={TaskId}", info.Id),
                ImaginePrepareLimits.Cpu,
                cancellationToken);
        }

        /// <summary>
        /// 解析视频输入 URL；悠船外部链接转换为悠船链接，失败时保留原链接。
        /// </summary>
        private async Task<string> ResolveVideoInputUrlAsync(TaskInfo info, string url, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return url;
            }

            var setting = GlobalConfiguration.Setting ?? new Setting();
            // 命中输入链接白名单：保留原链接，不抓取、不上传悠船 CDN
            if (setting.IsPromptLinkWhitelisted(url))
            {
                return url;
            }

            if (!Account.IsYouChuan
                || setting.EnableYouChuanPromptLink != true
                || url.Contains("youchuan", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            try
            {
                var res = await FetchPrepareFileAsync(url, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                if (res.Success && !string.IsNullOrWhiteSpace(res.Url))
                {
                    return res.Url;
                }

                if (res.Success && res.FileBytes?.Length > 0)
                {
                    var dataUrl = new DataUrl(res.ContentType, res.FileBytes);
                    var fileName = await PrepareImageFileAsync(dataUrl, setting, cancellationToken);

                    var uploadResult = await UploadStagedImagineInputWithLimitAsync(info, dataUrl, fileName, cancellationToken);
                    if (uploadResult?.Code == ReturnCode.SUCCESS && !string.IsNullOrWhiteSpace(uploadResult.Description))
                    {
                        return uploadResult.Description;
                    }
                }

                Log.Warning("视频图片链接转换失败，保留原始链接: TaskId={TaskId}, Msg={Msg}", info.Id, res?.Msg);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "视频图片链接转换异常，保留原始链接: TaskId={TaskId}", info.Id);
            }

            return url;
        }

        /// <summary>
        /// 准备/提示词转换阶段 URL 抓取：统一限流、超时和最大文件大小。
        /// </summary>
        private static async Task<FetchFileResult> FetchPrepareFileAsync(string url, CancellationToken cancellationToken, TimeSpan? timeout = null)
        {
            await ImaginePrepareLimits.Network.WaitAsync(cancellationToken);
            try
            {
                return await MjImageFetchHelper.FetchFileAsync(
                    url,
                    convertToWebp: false,
                    timeout: timeout ?? ImaginePrepareLimits.UrlFetchTimeout,
                    cancellationToken: cancellationToken,
                    maxBytes: ImaginePrepareLimits.UrlMaxBytes,
                    detectFileName: false);
            }
            finally
            {
                ImaginePrepareLimits.Network.Release();
            }
        }

        /// <summary>
        /// 准备阶段图片转码与文件名生成：统一走 CPU 限流。
        /// </summary>
        private static async Task<string> PrepareImageFileAsync(DataUrl dataUrl, Setting setting, CancellationToken cancellationToken)
        {
            await ImaginePrepareLimits.Cpu.WaitAsync(cancellationToken);
            try
            {
                PromptImageWebpConverter.TryConvertToWebP(dataUrl, setting);
                return await dataUrl.GenerateFileName();
            }
            finally
            {
                ImaginePrepareLimits.Cpu.Release();
            }
        }

        /// <summary>
        /// 准备阶段上传：统一走网络限流。
        /// </summary>
        private async Task<Message> UploadStagedImagineInputWithLimitAsync(TaskInfo info, DataUrl dataUrl, string fileName, CancellationToken cancellationToken)
        {
            await ImaginePrepareLimits.Network.WaitAsync(cancellationToken);
            try
            {
                return await UploadStagedImagineInputAsync(info, dataUrl, fileName);
            }
            finally
            {
                ImaginePrepareLimits.Network.Release();
            }
        }

        /// <summary>
        /// 提示词链接转换为悠船链接：上传走网络限流。
        /// </summary>
        private async Task<string> UploadYouChuanPromptImageWithLimitAsync(TaskInfo info, DataUrl dataUrl, string fileName, CancellationToken cancellationToken)
        {
            await ImaginePrepareLimits.Network.WaitAsync(cancellationToken);
            try
            {
                return await _ymTaskService.UploadFile(info, dataUrl.Data, fileName);
            }
            finally
            {
                ImaginePrepareLimits.Network.Release();
            }
        }

        /// <summary>
        /// 提示词链接转换为云存储链接：上传走网络限流。
        /// </summary>
        private async Task<string> UploadPromptImageToStorageWithLimitAsync(DataUrl dataUrl, string fileName, CancellationToken cancellationToken)
        {
            await ImaginePrepareLimits.Network.WaitAsync(cancellationToken);
            try
            {
                return await UploadToStorageAsync(fileName, dataUrl.MimeType, dataUrl.Data);
            }
            finally
            {
                ImaginePrepareLimits.Network.Release();
            }
        }

        /// <summary>
        /// 上传单张暂存垫图，返回可访问的图片链接
        /// </summary>
        private async Task<Message> UploadStagedImagineInputAsync(TaskInfo info, DataUrl dataUrl, string fileName)
        {
            if (Account.IsYouChuan)
            {
                var url = await _ymTaskService.UploadFile(info, dataUrl.Data, fileName);
                if (string.IsNullOrWhiteSpace(url))
                {
                    return Message.Of(ReturnCode.FAILURE, "垫图上传失败，请稍后重试");
                }

                return Message.Success(url);
            }

            var uploadResult = await UploadAsync(fileName, dataUrl);
            if (uploadResult.Code != ReturnCode.SUCCESS)
            {
                return uploadResult;
            }

            var imageUrl = uploadResult.Description;
            if (!imageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                var sendImageResult = await SendImageMessageAsync("upload image: " + imageUrl, imageUrl);
                if (sendImageResult.Code != ReturnCode.SUCCESS)
                {
                    return sendImageResult;
                }

                imageUrl = sendImageResult.Description;
            }

            return Message.Success(imageUrl);
        }

        /// <summary>
        /// 删除任务暂存的垫图数据
        /// </summary>
        private static void DeleteStagedImagineInputs(TaskInfo info, IEnumerable<ImagineInputRef> refs)
        {
            var keys = ImagineInputRef.CollectKeys(refs);
            if (keys.Length == 0)
            {
                return;
            }

            try
            {
                RedisHelper.Instance.Del(keys);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "删除异步垫图暂存失败: TaskId={TaskId}, Count={Count}", info?.Id, keys.Length);
            }
        }

        /// <summary>
        /// 查找符合条件的正在运行的任务。
        /// </summary>
        /// <param name="condition">条件</param>
        /// <returns>符合条件的正在运行的任务列表</returns>
        public IEnumerable<TaskInfo> FindRunningTask(Func<TaskInfo, bool> condition)
        {
            return GetRunningTasks().Where(condition);
        }

        /// <summary>
        /// 根据ID获取正在运行的任务。
        /// </summary>
        /// <param name="id">任务ID</param>
        /// <returns>任务信息</returns>
        public TaskInfo GetRunningTask(string id)
        {
            return GetRunningTasks().FirstOrDefault(t => id == t.Id);
        }

        /// <summary>
        /// 根据随机数获取正在运行的任务。
        /// </summary>
        /// <param name="nonce">随机数</param>
        /// <returns>任务信息</returns>
        public TaskInfo GetRunningTaskByNonce(string nonce)
        {
            if (string.IsNullOrWhiteSpace(nonce))
            {
                return null;
            }

            return FindRunningTask(c => c.Nonce == nonce).FirstOrDefault();
        }

        /// <summary>
        /// 根据消息ID获取正在运行的任务。
        /// </summary>
        /// <param name="messageId">消息ID</param>
        /// <returns>任务信息</returns>
        public TaskInfo GetRunningTaskByMessageId(string messageId)
        {
            if (string.IsNullOrWhiteSpace(messageId))
            {
                return null;
            }

            return FindRunningTask(c => c.MessageId == messageId).FirstOrDefault();
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose(bool isPublishToRedis = true)
        {
            try
            {
                Wss?.Dispose();

                // 任务取消
                _longToken.Cancel();

                // 清理后台任务
                if (_longTask != null && !_longTask.IsCompleted)
                {
                    try
                    {
                        _longTask.Wait();
                    }
                    catch
                    {
                        // Ignore exceptions from logging task
                    }
                }

                // 释放未完成的任务
                foreach (var info in _runningTasks)
                {
                    try
                    {
                        info.Value.Fail("强制取消");
                        SaveAndNotify(info.Value);
                    }
                    catch
                    {
                    }
                }

                _runningTasks.Clear();
                GlobalRunningTasks.Clear();
            }
            catch
            {
            }
            finally
            {
                // 最后清除缓存
                Account.ClearCache(isPublishToRedis);
            }
        }

        /// <summary>
        /// 绘画
        /// </summary>
        /// <param name="info"></param>
        /// <param name="prompt"></param>
        /// <param name="nonce"></param>
        /// <returns></returns>
        public async Task<Message> ImagineAsync(TaskInfo info, string prompt, string nonce)
        {
            prompt = await GetPrompt(prompt, info);

            var json = (info.RealBotType ?? info.BotType) == EBotType.MID_JOURNEY ? _paramsMap["imagine"] : _paramsMap["imagineniji"];
            var paramsStr = ReplaceInteractionParams(json, nonce);

            JObject paramsJson = JObject.Parse(paramsStr);
            paramsJson["data"]["options"][0]["value"] = prompt;

            return await PostJsonAndCheckStatusAsync(paramsJson.ToString());
        }

        /// <summary>
        /// 放大
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="index"></param>
        /// <param name="messageHash"></param>
        /// <param name="messageFlags"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> UpscaleAsync(string messageId, int index, string messageHash, int messageFlags, string nonce, EBotType botType)
        {
            string paramsStr = ReplaceInteractionParams(_paramsMap["upscale"], nonce, botType)
                .Replace("$message_id", messageId)
                .Replace("$index", index.ToString())
                .Replace("$message_hash", messageHash);

            var obj = JObject.Parse(paramsStr);

            if (obj.ContainsKey("message_flags"))
            {
                obj["message_flags"] = messageFlags;
            }
            else
            {
                obj.Add("message_flags", messageFlags);
            }

            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 变化
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="index"></param>
        /// <param name="messageHash"></param>
        /// <param name="messageFlags"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> VariationAsync(string messageId, int index, string messageHash, int messageFlags, string nonce, EBotType botType)
        {
            string paramsStr = ReplaceInteractionParams(_paramsMap["variation"], nonce, botType)
                .Replace("$message_id", messageId)
                .Replace("$index", index.ToString())
                .Replace("$message_hash", messageHash);
            var obj = JObject.Parse(paramsStr);

            if (obj.ContainsKey("message_flags"))
            {
                obj["message_flags"] = messageFlags;
            }
            else
            {
                obj.Add("message_flags", messageFlags);
            }

            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 执行动作
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="customId"></param>
        /// <param name="messageFlags"></param>
        /// <param name="nonce"></param>
        /// <param name="info"></param>
        /// <returns></returns>
        public async Task<Message> ActionAsync(
            string messageId,
            string customId,
            int messageFlags,
            string nonce,
            TaskInfo info)
        {
            var botType = info.RealBotType ?? info.BotType;

            string guid = null;
            string channelId = null;
            if (!string.IsNullOrWhiteSpace(info.SubInstanceId))
            {
                if (Account.SubChannelValues.ContainsKey(info.SubInstanceId))
                {
                    guid = Account.SubChannelValues[info.SubInstanceId];
                    channelId = info.SubInstanceId;
                }
            }

            var paramsStr = ReplaceInteractionParams(_paramsMap["action"], nonce, botType,
                guid, channelId)
                .Replace("$message_id", messageId);

            var obj = JObject.Parse(paramsStr);

            if (obj.ContainsKey("message_flags"))
            {
                obj["message_flags"] = messageFlags;
            }
            else
            {
                obj.Add("message_flags", messageFlags);
            }

            obj["data"]["custom_id"] = customId;

            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 图片 seed 值
        /// </summary>
        /// <param name="jobId"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> SeedAsync(string jobId, string nonce, EBotType botType)
        {
            // 私聊频道
            var json = botType == EBotType.MID_JOURNEY ? _paramsMap["seed"] : _paramsMap["seedniji"];
            var paramsStr = json
              .Replace("$channel_id", botType == EBotType.MID_JOURNEY ? Account.PrivateChannelId : Account.NijiBotChannelId)
              .Replace("$session_id", DefaultSessionId)
              .Replace("$nonce", nonce)
              .Replace("$job_id", jobId);

            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 图片 seed 值消息
        /// </summary>
        /// <param name="url"></param>
        /// <returns></returns>
        public async Task<Message> SeedMessagesAsync(string url)
        {
            try
            {
                //if (!JwtTokenValidate(Account.UserToken))
                //{
                //    return Message.Of(ReturnCode.VALIDATION_ERROR, "令牌错误");
                //}

                // 解码
                url = System.Web.HttpUtility.UrlDecode(url);

                HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Put, url)
                {
                    Content = new StringContent("", Encoding.UTF8, "application/json")
                };

                request.Headers.UserAgent.ParseAdd(Account.UserAgent);

                // 设置 request Authorization 为 UserToken，不需要 Bearer 前缀
                request.Headers.Add("Authorization", Account.UserToken);

                var response = await _httpClient.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
                {
                    return Message.Success();
                }

                _logger.Error("Seed Http 请求执行失败 {@0}, {@1}, {@2}", url, response.StatusCode, response.Content);

                return Message.Of((int)response.StatusCode, "请求失败");
            }
            catch (HttpRequestException e)
            {
                _logger.Error(e, "Seed Http 请求执行异常 {@0}", url);

                return Message.Of(ReturnCode.FAILURE, e.Message?.Substring(0, Math.Min(e.Message.Length, 100)) ?? "未知错误");
            }
        }

        /// <summary>
        /// 自定义变焦
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="customId"></param>
        /// <param name="prompt"></param>
        /// <param name="nonce"></param>
        /// <returns></returns>
        public async Task<Message> ZoomAsync(TaskInfo info, string messageId, string customId, string prompt, string nonce)
        {
            customId = customId.Replace("MJ::CustomZoom::", "MJ::OutpaintCustomZoomModal::");
            prompt = await GetPrompt(prompt, info);

            string paramsStr = ReplaceInteractionParams(_paramsMap["zoom"], nonce, info.RealBotType ?? info.BotType)
                .Replace("$message_id", messageId);
            //.Replace("$prompt", prompt);

            var obj = JObject.Parse(paramsStr);

            obj["data"]["custom_id"] = customId;
            obj["data"]["components"][0]["components"][0]["value"] = prompt;

            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 图生文 - 生图
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="customId"></param>
        /// <param name="prompt"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> PicReaderAsync(TaskInfo info, string messageId, string customId, string prompt, string nonce, EBotType botType)
        {
            var index = customId.Split("::").LastOrDefault();
            prompt = await GetPrompt(prompt, info);

            string paramsStr = ReplaceInteractionParams(_paramsMap["picreader"], nonce, botType)
                .Replace("$message_id", messageId)
                .Replace("$index", index);

            var obj = JObject.Parse(paramsStr);
            obj["data"]["components"][0]["components"][0]["value"] = prompt;
            paramsStr = obj.ToString();

            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// Remix 操作
        /// </summary>
        /// <param name="action"></param>
        /// <param name="messageId"></param>
        /// <param name="modal"></param>
        /// <param name="customId"></param>
        /// <param name="prompt"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> RemixAsync(TaskInfo info, TaskAction action, string messageId, string modal, string customId, string prompt, string nonce, EBotType botType)
        {
            prompt = await GetPrompt(prompt, info);

            string paramsStr = ReplaceInteractionParams(_paramsMap["remix"], nonce, botType)
                .Replace("$message_id", messageId)
                .Replace("$custom_id", customId)
                .Replace("$modal", modal);

            var obj = JObject.Parse(paramsStr);
            obj["data"]["components"][0]["components"][0]["value"] = prompt;
            paramsStr = obj.ToString();

            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 执行 info 操作
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> InfoAsync(string nonce, EBotType botType)
        {
            var content = botType == EBotType.MID_JOURNEY ? _paramsMap["info"] : _paramsMap["infoniji"];

            var paramsStr = ReplaceInteractionParams(content, nonce);
            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 执行 settings button 操作
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="custom_id"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> SettingButtonAsync(string nonce, string custom_id, EBotType botType)
        {
            var paramsStr = ReplaceInteractionParams(_paramsMap["settingbutton"], nonce)
                .Replace("$custom_id", custom_id);

            if (botType == EBotType.NIJI_JOURNEY)
            {
                paramsStr = paramsStr
                    .Replace("$application_id", Constants.NIJI_APPLICATION_ID)
                    .Replace("$message_id", Account.NijiSettingsMessageId);
            }
            else if (botType == EBotType.MID_JOURNEY)
            {
                paramsStr = paramsStr
                    .Replace("$application_id", Constants.MJ_APPLICATION_ID)
                    .Replace("$message_id", Account.SettingsMessageId);
            }

            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// MJ 执行 settings select 操作
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="values"></param>
        /// <returns></returns>
        public async Task<Message> SettingSelectAsync(string nonce, string values)
        {
            var paramsStr = ReplaceInteractionParams(_paramsMap["settingselect"], nonce)
              .Replace("$message_id", Account.SettingsMessageId)
              .Replace("$values", values);
            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 执行 setting 操作
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> SettingAsync(string nonce, EBotType botType)
        {
            var content = botType == EBotType.NIJI_JOURNEY ? _paramsMap["settingniji"] : _paramsMap["setting"];

            var paramsStr = ReplaceInteractionParams(content, nonce);

            //var obj = JObject.Parse(paramsStr);
            //paramsStr = obj.ToString();

            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 根据 job id 显示任务信息
        /// </summary>
        /// <param name="jobId"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> ShowAsync(string jobId, string nonce, EBotType botType)
        {
            var content = botType == EBotType.MID_JOURNEY ? _paramsMap["show"] : _paramsMap["showniji"];

            var paramsStr = ReplaceInteractionParams(content, nonce)
                .Replace("$value", jobId);

            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 获取 prompt 格式化
        /// </summary>
        /// <param name="prompt"></param>
        /// <param name="info"></param>
        /// <returns></returns>
        public async Task<string> GetPrompt(string prompt, TaskInfo info)
        {
            var acc = Account;

            if (string.IsNullOrWhiteSpace(prompt))
            {
                return prompt;
            }

            // 移除换行符
            prompt = prompt.Replace("\r", " ").Replace("\n", " ").Replace("  ", " ");

            // 如果开启 niji 转 mj
            if (info.RealBotType == EBotType.MID_JOURNEY && info.BotType == EBotType.NIJI_JOURNEY)
            {
                if (!prompt.Contains("--niji"))
                {
                    prompt += " --niji";
                }
            }

            // 将 2 个空格替换为 1 个空格
            // 将 " -- " 替换为 " "
            prompt = prompt.Replace(" -- ", " ").Replace("  ", " ").Replace("  ", " ").Replace("  ", " ").Trim();

            // 使用正则替换超过 --- 3个 - 的替换为 " "
            prompt = Regex.Replace(prompt, @"-{3,}", " ");

            // 任务指定速度模式
            if (info != null && info.Mode != null)
            {
                prompt = prompt.AppendSpeedMode(info.Mode);
            }

            // 允许速度模式
            if (acc.AllowModes?.Count > 0)
            {
                // 计算不允许的速度模式，并删除相关参数
                var notAllowModes = new List<string>();
                if (!acc.AllowModes.Contains(GenerationSpeedMode.RELAX))
                {
                    notAllowModes.Add("--relax");
                }
                if (!acc.AllowModes.Contains(GenerationSpeedMode.FAST))
                {
                    notAllowModes.Add("--fast");
                }
                if (!acc.AllowModes.Contains(GenerationSpeedMode.TURBO))
                {
                    notAllowModes.Add("--turbo");
                }

                // 移除 prompt 可能的的参数
                foreach (var mode in notAllowModes)
                {
                    prompt = prompt.Replace(mode, "");
                }
            }

            // 如果快速模式用完了，且启用自动切换慢速
            if (acc.FastExhausted && acc.EnableAutoSetRelax == true)
            {
                prompt = prompt.AppendSpeedMode(GenerationSpeedMode.RELAX);
            }

            // 指定生成速度模式
            if (acc.Mode != null)
            {
                prompt = prompt.AppendSpeedMode(acc.Mode);
            }
            else
            {
                // 如果悠船账号, 开启慢速优先模式
                // 请求已明确指定速度（路径或提示词）时不再自动降速，避免请求速度被静默切换
                if (Account.IsYouChuan && Account.YouChuanEnablePreferRelax
                    && info.RequestMode == null
                    && info.Mode != GenerationSpeedMode.RELAX
                    && info.Action != TaskAction.UPSCALE
                    && info.Action != TaskAction.DESCRIBE
                    && info.Action != TaskAction.VIDEO)
                {
                    // 如果有慢速和快速，且前台允许快速和慢速
                    if (acc.AllowModes == null || (acc.AllowModes.Contains(GenerationSpeedMode.FAST) && acc.AllowModes.Contains(GenerationSpeedMode.RELAX)))
                    {
                        if (IsYouChuanAllowRelax())
                        {
                            prompt = prompt.AppendSpeedMode(GenerationSpeedMode.RELAX);
                        }
                    }
                }

                // 仅适用于官方账号
                // 未指定速度
                // 如果用户开启了清除提示词，且前台没有请求速度，则清除速度
                if (Account.IsOfficial && GlobalConfiguration.Setting.PrivateRemoveRequestSpeedMode && info.RequestMode == null)
                {
                    prompt = prompt.RemoveSpeedMode();
                }
            }

            // 草稿处理
            if (Account.IsDraft)
            {
                // 追加草稿、移除版本
                prompt = prompt.AppendDraftMode().RemoveVersionParams();
            }

            // 是否开启 Discord 防撞图机制，自动追加 --seed
            if (info.IsDiscord && GlobalConfiguration.Setting.EnableDiscordAppendSeed)
            {
                if (info.Action == TaskAction.IMAGINE || info.Action == TaskAction.BLEND || info.Action == TaskAction.VIDEO)
                {
                    if (string.IsNullOrEmpty(info.Seed) && !prompt.Contains("--seed", StringComparison.OrdinalIgnoreCase))
                    {
                        var seed = Random.Shared.NextInt64(uint.MaxValue);
                        prompt += $" --seed {seed}";
                        info.Seed = seed.ToString();
                    }
                }
            }

            //// 处理转义字符引号等
            //return prompt.Replace("\\\"", "\"").Replace("\\'", "'").Replace("\\\\", "\\");

            // 转为云存储链接或悠船官方链接/全球加速链接
            prompt = await ConvertPromptUrlsAsync(prompt, info);

            return prompt;
        }

        /// <summary>
        /// 对 prompt 中含有 url 的进行转换为云存储/官方链接/全球加速链接处理
        /// 同一个 url 24 小时内有效缓存
        /// </summary>
        /// <param name="prompt"></param>
        /// <returns></returns>
        public async Task<string> ConvertPromptUrlsAsync(string prompt, TaskInfo info)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return prompt;
            }

            var setting = GlobalConfiguration.Setting;

            // WebP 配置参与缓存键，避免切换开关/忽略格式后命中旧缓存
            var webpCacheKey = setting.EnablePromptImageWebp
                ? ":webp:" + string.Join(",", (setting.PromptImageWebpIgnoreFormats ?? [".gif"])
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim().ToLowerInvariant())
                    .Distinct()
                    .OrderBy(x => x))
                : "";

            // 提取 prompt 中的 url，使用正则表达式提取
            var urls = prompt.ExtractUrls();
            if (urls == null || urls.Count == 0)
            {
                return prompt;
            }

            // 自定义垫图替换规则：命中的链接直接替换为指定链接（例如：垫图、混图、参考图等），并且不再抓取/上传云存储
            var replacedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var url in urls)
            {
                if (setting.TryReplacePromptLinkRule(url, out var ruleNewUrl))
                {
                    prompt = prompt.Replace(url, ruleNewUrl);
                    replacedUrls.Add(url);
                }
            }

            // 输入链接白名单：在替换规则之后判断，命中的链接不抓取/不转存（云存储、悠船、全球加速），完全保留原链接
            var whitelistedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var url in urls)
            {
                if (setting.IsPromptLinkWhitelisted(url))
                {
                    whitelistedUrls.Add(url);
                }
            }

            if (whitelistedUrls.Count > 0)
            {
                var hosts = whitelistedUrls
                    .Select(x => Uri.TryCreate(x, UriKind.Absolute, out var u) ? u.Host : x)
                    .Distinct();
                _logger.Debug("提示词输入链接命中白名单，跳过抓取/转存: {Hosts}", string.Join(",", hosts));
            }

            var urlDic = new Dictionary<string, string>();
            // 异步垫图准备阶段已经上传并写入提示词的链接，不再重复抓取/转换
            var preparedUrls = ImagineInputRef.ParseUrls(info.GetProperty(Constants.TASK_PROPERTY_IMAGINE_PREPARED_URLS));
            // 仅 imagine 使用短超时；其他动作使用准备阶段统一的 10 分钟上限
            var fetchTimeout = info.Action == TaskAction.IMAGINE
                ? ImagineUrlFetchTimeout
                : ImaginePrepareLimits.UrlFetchTimeout;
            var cancellationToken = _longToken.Token;

            // 悠船官方链接转换与云存储转换开关无关：
            // 原始 URL 直接提交给悠船前仍需要转换（保持原有同步提交行为）
            if (info.IsPartner && setting.EnableYouChuanPromptLink)
            {
                foreach (var url in urls)
                {
                    // 已命中自定义垫图替换规则或已准备的链接，保留原链接，不再进行后续转换
                    if (ImagineInputRef.ShouldSkipConversion(url, replacedUrls, preparedUrls))
                    {
                        continue;
                    }

                    // 命中输入链接白名单：保留原链接，不转换为悠船链接
                    if (whitelistedUrls.Contains(url))
                    {
                        continue;
                    }

                    // 已经是了悠船链接
                    if (url.Contains("youchuan", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        // 转为悠船官方链接，缓存默认 24 小时
                        var ycOkUrl = await AdaptiveCache.GetOrCreateAsync($"fetchimg:yc_{url}{webpCacheKey}", async () =>
                        {
                            var res = await FetchPrepareFileAsync(url, cancellationToken, fetchTimeout);
                            cancellationToken.ThrowIfCancellationRequested();

                            if (res.Success && !string.IsNullOrWhiteSpace(res.Url))
                            {
                                return res.Url;
                            }

                            if (res.Success && res.FileBytes?.Length > 0)
                            {
                                var dataUrl = new DataUrl(res.ContentType, res.FileBytes);
                                var fileName = await PrepareImageFileAsync(dataUrl, setting, cancellationToken);
                                var resUrl = await UploadYouChuanPromptImageWithLimitAsync(info, dataUrl, fileName, cancellationToken);
                                if (string.IsNullOrWhiteSpace(resUrl))
                                {
                                    throw new LogicException(ReturnCode.FAILURE, "悠船链接转换失败");
                                }

                                return resUrl;
                            }

                            throw new LogicException($"解析链接失败: {res?.Msg}");
                        }, TimeSpan.FromDays(1));

                        urlDic[url] = ycOkUrl;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
                        _logger.Warning(ex, "解析悠船 url 异常 {Host}", host);
                    }
                }
            }

            // 未开启提示词链接转换保存到云存储
            if (!setting.EnableConvertPromptLinkStorage)
            {
                foreach (var item in urlDic)
                {
                    prompt = prompt.Replace(item.Key, item.Value);
                }

                return prompt;
            }

            //// 未开启用户上传
            //if (!GlobalConfiguration.Setting.EnableSaveUserUploadBase64)
            //{
            //    return prompt;
            //}

            foreach (var url in urls)
            {
                // 已命中自定义垫图替换规则、已转为悠船链接或已准备的链接，不再进行后续转换
                if (ImagineInputRef.ShouldSkipConversion(url, replacedUrls, preparedUrls, urlDic.ContainsKey(url)))
                {
                    continue;
                }

                // 命中输入链接白名单：保留原链接，不抓取、不上传云存储
                if (whitelistedUrls.Contains(url))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // 白名单判断
                    if (MjImageFetchHelper.IsWhiteHost(url))
                    {
                        continue;
                    }
                    // 加速域名判断
                    if (MjImageFetchHelper.IsCdnHost(url))
                    {
                        continue;
                    }
                    // 悠船账号使用悠船 CDN 链接时无需转存云存储，避免重复抓取上游图片
                    if (info.IsPartner
                        && (url.Contains(TaskInfo.YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                            || url.Contains(TaskInfo.YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    // 转为云存储链接，缓存默认 24 小时
                    var okUrl = await AdaptiveCache.GetOrCreateAsync($"fetchimg:{url}{webpCacheKey}", async () =>
                    {
                        var res = await FetchPrepareFileAsync(url, cancellationToken, fetchTimeout);
                        cancellationToken.ThrowIfCancellationRequested();

                        if (res.Success && !string.IsNullOrWhiteSpace(res.Url))
                        {
                            return res.Url;
                        }

                        if (res.Success && res.FileBytes?.Length > 0)
                        {
                            var dataUrl = new DataUrl(res.ContentType, res.FileBytes);
                            var fileName = await PrepareImageFileAsync(dataUrl, setting, cancellationToken);
                            var resUrl = await UploadPromptImageToStorageWithLimitAsync(dataUrl, fileName, cancellationToken);
                            if (string.IsNullOrWhiteSpace(resUrl))
                            {
                                throw new LogicException(ReturnCode.FAILURE, "链接转换失败");
                            }

                            return resUrl;
                        }

                        throw new LogicException($"解析链接失败: {res?.Msg}");
                    }, TimeSpan.FromDays(1));

                    urlDic[url] = okUrl;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
                    _logger.Warning(ex, "解析 url 异常 {Host}", host);
                }
            }

            // 替换 url
            foreach (var item in urlDic)
            {
                prompt = prompt.Replace(item.Key, item.Value);
            }

            // 转全球加速地址
            var storage = StorageHelper.Instance?.GetBaseStorage();
            if (!string.IsNullOrWhiteSpace(storage?.GlobalCustomCdn))
            {
                foreach (var url in urls)
                {
                    // 命中输入链接白名单：完全保留原链接，不做全球加速重写
                    if (whitelistedUrls.Contains(url))
                    {
                        continue;
                    }

                    var newUrl = url.ToGlobalCdn();
                    if (newUrl != url)
                    {
                        prompt = prompt.Replace(url, newUrl);
                    }
                }
            }

            return prompt;
        }

        /// <summary>
        /// 局部重绘
        /// </summary>
        /// <param name="customId"></param>
        /// <param name="prompt"></param>
        /// <param name="maskBase64"></param>
        /// <returns></returns>
        public async Task<Message> InpaintAsync(TaskInfo info, string customId, string prompt, string maskBase64)
        {
            try
            {
                prompt = await GetPrompt(prompt, info);

                customId = customId?.Replace("MJ::iframe::", "");

                // mask.replace(/^data:.+?;base64,/, ''),
                maskBase64 = maskBase64?.Replace("data:image/png;base64,", "");

                var obj = new
                {
                    customId = customId,
                    //full_prompt = null,
                    mask = maskBase64,
                    prompt = prompt,
                    userId = "0",
                    username = "0",
                };
                var paramsStr = Newtonsoft.Json.JsonConvert.SerializeObject(obj);

                // NIJI 也是这个链接
                var response = await PostJsonAsync("https://936929561302675456.discordsays.com/inpaint/api/submit-job",
                    paramsStr);

                if (response.StatusCode == System.Net.HttpStatusCode.OK)
                {
                    return Message.Success();
                }

                return Message.Of((int)response.StatusCode, "提交失败");
            }
            catch (HttpRequestException e)
            {
                _logger.Error(e, "局部重绘请求执行异常 {@0}", info);

                return Message.Of(ReturnCode.FAILURE, e.Message?.Substring(0, Math.Min(e.Message.Length, 100)) ?? "未知错误");
            }
        }

        /// <summary>
        /// 重新生成
        /// </summary>
        /// <param name="messageId"></param>
        /// <param name="messageHash"></param>
        /// <param name="messageFlags"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> RerollAsync(string messageId, string messageHash, int messageFlags, string nonce, EBotType botType)
        {
            string paramsStr = ReplaceInteractionParams(_paramsMap["reroll"], nonce, botType)
                .Replace("$message_id", messageId)
                .Replace("$message_hash", messageHash);
            var obj = JObject.Parse(paramsStr);

            if (obj.ContainsKey("message_flags"))
            {
                obj["message_flags"] = messageFlags;
            }
            else
            {
                obj.Add("message_flags", messageFlags);
            }

            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 解析描述
        /// </summary>
        /// <param name="finalFileName"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> DescribeAsync(string finalFileName, string nonce, EBotType botType)
        {
            string fileName = finalFileName.Substring(finalFileName.LastIndexOf("/") + 1);

            var json = botType == EBotType.NIJI_JOURNEY ? _paramsMap["describeniji"] : _paramsMap["describe"];
            string paramsStr = ReplaceInteractionParams(json, nonce)
                .Replace("$file_name", fileName)
                .Replace("$final_file_name", finalFileName);
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 解析描述
        /// </summary>
        /// <param name="link"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> DescribeByLinkAsync(string link, string nonce, EBotType botType)
        {
            var json = botType == EBotType.NIJI_JOURNEY ? _paramsMap["describenijilink"] : _paramsMap["describelink"];
            string paramsStr = ReplaceInteractionParams(json, nonce)
                .Replace("$link", link);
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 上传一个较长的提示词，mj 可以返回一组简要的提示词
        /// </summary>
        /// <param name="prompt"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> ShortenAsync(TaskInfo info, string prompt, string nonce, EBotType botType)
        {
            prompt = await GetPrompt(prompt, info);

            var json = botType == EBotType.MID_JOURNEY || prompt.Contains("--niji") ? _paramsMap["shorten"] : _paramsMap["shortenniji"];
            var paramsStr = ReplaceInteractionParams(json, nonce);

            var obj = JObject.Parse(paramsStr);
            obj["data"]["options"][0]["value"] = prompt;
            paramsStr = obj.ToString();

            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 合成
        /// </summary>
        /// <param name="finalFileNames"></param>
        /// <param name="dimensions"></param>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> BlendAsync(List<string> finalFileNames, BlendDimensions dimensions, string nonce, EBotType botType)
        {
            var json = botType == EBotType.MID_JOURNEY || GlobalConfiguration.Setting.EnableConvertNijiToMj ? _paramsMap["blend"] : _paramsMap["blendniji"];

            string paramsStr = ReplaceInteractionParams(json, nonce);
            JObject paramsJson = JObject.Parse(paramsStr);
            JArray options = (JArray)paramsJson["data"]["options"];
            JArray attachments = (JArray)paramsJson["data"]["attachments"];
            for (int i = 0; i < finalFileNames.Count; i++)
            {
                string finalFileName = finalFileNames[i];
                string fileName = finalFileName.Substring(finalFileName.LastIndexOf("/") + 1);
                JObject attachment = new JObject
                {
                    ["id"] = i.ToString(),
                    ["filename"] = fileName,
                    ["uploaded_filename"] = finalFileName
                };
                attachments.Add(attachment);
                JObject option = new JObject
                {
                    ["type"] = 11,
                    ["name"] = $"image{i + 1}",
                    ["value"] = i
                };
                options.Add(option);
            }
            options.Add(new JObject
            {
                ["type"] = 3,
                ["name"] = "dimensions",
                ["value"] = $"--ar {dimensions.GetValue()}"
            });
            return await PostJsonAndCheckStatusAsync(paramsJson.ToString());
        }

        private string ReplaceInteractionParams(string paramsStr, string nonce,
            string guid = null, string channelId = null)
        {
            return paramsStr.Replace("$guild_id", guid ?? Account.GuildId)
                .Replace("$channel_id", channelId ?? Account.ChannelId)
                .Replace("$session_id", DefaultSessionId)
                .Replace("$nonce", nonce);
        }

        private string ReplaceInteractionParams(string paramsStr, string nonce, EBotType botType,
            string guid = null, string channelId = null)
        {
            var str = ReplaceInteractionParams(paramsStr, nonce, guid, channelId);

            if (botType == EBotType.MID_JOURNEY)
            {
                str = str.Replace("$application_id", Constants.MJ_APPLICATION_ID);
            }
            else if (botType == EBotType.NIJI_JOURNEY)
            {
                str = str.Replace("$application_id", Constants.NIJI_APPLICATION_ID);
            }

            return str;
        }

        /// <summary>
        /// 上传文件到文件存储。
        /// 如果调用方已经传入对象存储 URL，则直接复用，避免重复上传拖慢任务提交。
        /// </summary>
        /// <param name="fileName">目标文件名（仅本地/云存储上传时使用）</param>
        /// <param name="dataUrl">图片数据，支持 base64 或 http URL</param>
        /// <returns>上传结果，Description 为可访问的图片 URL</returns>
        public async Task<Message> UploadAsync(string fileName, DataUrl dataUrl)
        {
            if (dataUrl == null)
            {
                return Message.Of(ReturnCode.FAILURE, "图片数据不能为空");
            }

            // 用户已先上传到对象存储时，直接复用 URL，代理不再重复上传。
            if ((dataUrl.Data == null || dataUrl.Data.Length == 0)
                && !string.IsNullOrWhiteSpace(dataUrl.Url))
            {
                return Message.Success(dataUrl.Url);
            }

            try
            {
                var url = await UploadToStorageAsync(fileName, dataUrl.MimeType, dataUrl.Data);
                return Message.Success(url);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "上传图片到云存储异常");

                return Message.Of(ReturnCode.FAILURE, "上传图片到云存储异常");
            }

            //// 保存用户上传的 base64 到文件存储
            //if (GlobalConfiguration.Setting.EnableSaveUserUploadBase64)
            //{
            //    try
            //    {
            //        var url = await UploadToStorageAsync(fileName, dataUrl.MimeType, dataUrl.Data);
            //        return Message.Success(url);
            //    }
            //    catch (Exception ex)
            //    {
            //        _logger.Warning(ex, "上传图片到加速站点异常");
            //        return Message.Of(ReturnCode.FAILURE, "上传图片到加速站点异常");
            //    }
            //}

            return Message.Of(ReturnCode.VALIDATION_ERROR, "上传图片失败，未启用用户上传功能");

            //// 已废弃，禁止上传到 Discord 服务器，改为直接上传到文件存储，并返回链接
            //try
            //{
            //    JObject fileObj = new JObject
            //    {
            //        ["filename"] = fileName,
            //        ["file_size"] = dataUrl.Data.Length,
            //        ["id"] = "0"
            //    };
            //    JObject paramsJson = new JObject
            //    {
            //        ["files"] = new JArray { fileObj }
            //    };
            //    HttpResponseMessage response = await PostJsonAsync(_discordAttachmentUrl, paramsJson.ToString());
            //    if (response.StatusCode != System.Net.HttpStatusCode.OK)
            //    {
            //        _logger.Error("上传图片到discord失败, status: {StatusCode}, msg: {Body}", response.StatusCode, await response.Content.ReadAsStringAsync());
            //        return Message.Of(ReturnCode.VALIDATION_ERROR, "上传图片到discord失败");
            //    }
            //    JArray array = JObject.Parse(await response.Content.ReadAsStringAsync())["attachments"] as JArray;
            //    if (array == null || array.Count == 0)
            //    {
            //        return Message.Of(ReturnCode.VALIDATION_ERROR, "上传图片到discord失败");
            //    }
            //    string uploadUrl = array[0]["upload_url"].ToString();
            //    string uploadFilename = array[0]["upload_filename"].ToString();

            //    await PutFileAsync(uploadUrl, dataUrl);

            //    return Message.Success(uploadFilename);
            //}
            //catch (Exception e)
            //{
            //    _logger.Error(e, "上传图片到discord失败");

            //    return Message.Of(ReturnCode.FAILURE, "上传图片到discord失败");
            //}
        }

        /// <summary>
        /// 上传到云存储，返回可访问的链接，如果上传失败会抛出异常
        /// </summary>
        /// <param name="fileName"></param>
        /// <param name="contentType"></param>
        /// <param name="fileBytes"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        private async Task<string> UploadToStorageAsync(string fileName, string contentType, byte[] fileBytes)
        {
            var localPath = $"attachments/{DateTime.Now:yyyyMMdd}/{fileName}";
            var mm = MimeTypeHelper.GetMimeType(Path.GetFileName(localPath), "image/png");
            var stream = new MemoryStream(fileBytes);
            var res = StorageHelper.Instance?.SaveAsync(stream, localPath, contentType ?? mm);
            if (string.IsNullOrWhiteSpace(res?.Url))
            {
                Log.Warning("上传图片到加速站点失败, localPath: {@0}, contentType: {@1}", localPath, contentType);
                throw new LogicException("上传图片到加速站点失败");
            }
            return res.Url;
        }

        public async Task<Message> SendImageMessageAsync(string content, string finalFileName)
        {
            string fileName = finalFileName.Substring(finalFileName.LastIndexOf("/") + 1);
            string paramsStr = _paramsMap["message"]
                .Replace("$content", content)
                .Replace("$channel_id", Account.ChannelId)
                .Replace("$file_name", fileName)
                .Replace("$final_file_name", finalFileName);
            HttpResponseMessage response = await PostJsonAsync(_discordMessageUrl, paramsStr);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                _logger.Error("发送图片消息到discord失败, status: {StatusCode}, msg: {Body}", response.StatusCode, await response.Content.ReadAsStringAsync());
                return Message.Of(ReturnCode.VALIDATION_ERROR, "发送图片消息到discord失败");
            }
            JObject result = JObject.Parse(await response.Content.ReadAsStringAsync());
            JArray attachments = result["attachments"] as JArray;
            if (attachments != null && attachments.Count > 0)
            {
                return Message.Success(attachments[0]["url"].ToString());
            }
            return Message.Failure("发送图片消息到discord失败: 图片不存在");
        }

        /// <summary>
        /// 自动读 discord 最后一条消息（设置为已读）
        /// </summary>
        /// <param name="lastMessageId"></param>
        /// <returns></returns>
        public async Task<Message> ReadMessageAsync(string lastMessageId)
        {
            if (string.IsNullOrWhiteSpace(lastMessageId))
            {
                return Message.Of(ReturnCode.VALIDATION_ERROR, "lastMessageId 不能为空");
            }

            var paramsStr = @"{""token"":null,""last_viewed"":3496}";
            var url = $"{_discordMessageUrl}/{lastMessageId}/ack";

            HttpResponseMessage response = await PostJsonAsync(url, paramsStr);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                _logger.Error("自动读discord消息失败, status: {StatusCode}, msg: {Body}", response.StatusCode, await response.Content.ReadAsStringAsync());
                return Message.Of(ReturnCode.VALIDATION_ERROR, "自动读discord消息失败");
            }
            return Message.Success();
        }

        private async Task PutFileAsync(string uploadUrl, DataUrl dataUrl)
        {
            uploadUrl = DiscordHelper.GetDiscordUploadUrl(uploadUrl);
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ByteArrayContent(dataUrl.Data)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(dataUrl.MimeType);
            request.Content.Headers.ContentLength = dataUrl.Data.Length;
            request.Headers.UserAgent.ParseAdd(Account.UserAgent);
            await _httpClient.SendAsync(request);
        }

        private async Task<HttpResponseMessage> PostJsonAsync(string url, string paramsStr)
        {
            //if (!JwtTokenValidate(Account.UserToken))
            //{
            //    throw new LogicException(ReturnCode.VALIDATION_ERROR, "令牌错误");
            //}

            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(paramsStr, Encoding.UTF8, "application/json")
            };

            request.Headers.UserAgent.ParseAdd(Account.UserAgent);

            // 设置 request Authorization 为 UserToken，不需要 Bearer 前缀
            request.Headers.Add("Authorization", Account.UserToken);

            return await _httpClient.SendAsync(request);
        }

        private async Task<Message> PostJsonAndCheckStatusAsync(string paramsStr)
        {
            // 如果 TooManyRequests 请求失败，则重拾最多 3 次
            var count = 5;

            // 已处理的 message id
            var messageIds = new List<string>();
            do
            {
                HttpResponseMessage response = null;
                try
                {
                    response = await PostJsonAsync(_discordInteractionUrl, paramsStr);
                    if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
                    {
                        return Message.Success();
                    }
                    else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        count--;
                        if (count > 0)
                        {
                            // 等待 3~6 秒
                            var random = new Random();
                            var seconds = random.Next(3, 6);
                            await Task.Delay(seconds * 1000);

                            _logger.Warning("Http 请求执行频繁，等待重试 {@0}, {@1}, {@2}", paramsStr, response.StatusCode, response.Content);
                            continue;
                        }
                    }
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        count--;

                        if (count > 0)
                        {
                            // 等待 3~6 秒
                            var random = new Random();
                            var seconds = random.Next(3, 6);
                            await Task.Delay(seconds * 1000);

                            // 当是 NotFound 时
                            // 可能是 message id 错乱导致
                            if (paramsStr.Contains("message_id") && paramsStr.Contains("nonce"))
                            {
                                var obj = JObject.Parse(paramsStr);
                                if (obj.ContainsKey("message_id") && obj.ContainsKey("nonce"))
                                {
                                    var nonce = obj["nonce"].ToString();
                                    var message_id = obj["message_id"].ToString();
                                    if (!string.IsNullOrEmpty(nonce) && !string.IsNullOrWhiteSpace(message_id))
                                    {
                                        messageIds.Add(message_id);

                                        var t = GetRunningTaskByNonce(nonce);
                                        if (t != null && !string.IsNullOrWhiteSpace(t.ParentId))
                                        {
                                            var p = _freeSql.Get<TaskInfo>(t.ParentId);
                                            if (p != null)
                                            {
                                                var newMessageId = p.MessageIds.Where(c => !messageIds.Contains(c)).FirstOrDefault();
                                                if (!string.IsNullOrWhiteSpace(newMessageId))
                                                {
                                                    obj["message_id"] = newMessageId;

                                                    var oldStr = paramsStr;
                                                    paramsStr = obj.ToString();

                                                    _logger.Warning("Http 可能消息错乱，等待重试 {@0}, {@1}, {@2}, {@3}", oldStr, paramsStr, response.StatusCode, response.Content);
                                                    continue;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    _logger.Error("Http 请求执行失败 {@0}, {@1}, {@2}", paramsStr, response.StatusCode, response.Content);

                    var error = $"{response.StatusCode}: {paramsStr.Substring(0, Math.Min(paramsStr.Length, 1000))}";

                    // 如果是 403 则直接禁用账号
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        _logger.Error("Http 请求没有操作权限，禁用账号 {@0}", paramsStr);

                        Account.Enable = false;
                        Account.DisabledReason = "请求没有操作权限";

                        _freeSql.Update<DiscordAccount>()
                            .Set(c => c.DisabledReason, Account.DisabledReason)
                            .Set(c => c.Enable, Account.Enable)
                            .Where(c => c.Id == Account.Id)
                            .ExecuteAffrows();

                        Account.ClearCache();

                        Dispose();

                        return Message.Of(ReturnCode.FAILURE, "请求失败，禁用账号");
                    }

                    return Message.Of((int)response.StatusCode, error);
                }
                catch (HttpRequestException e)
                {
                    _logger.Error(e, "Http 请求执行异常 {@0}", paramsStr);

                    return Message.Of(ReturnCode.FAILURE, e.Message?.Substring(0, Math.Min(e.Message.Length, 100)) ?? "未知错误");
                }
            } while (true);
        }

        /// <summary>
        /// 全局切换 fast 模式
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> FastAsync(string nonce, EBotType botType)
        {
            var acc = Account;

            if (botType == EBotType.NIJI_JOURNEY && acc.EnableNiji != true)
            {
                return Message.Success("忽略提交，未开启 niji");
            }

            if (botType == EBotType.MID_JOURNEY && acc.EnableMj != true)
            {
                return Message.Success("忽略提交，未开启 mj");
            }

            var json = botType == EBotType.MID_JOURNEY ? _paramsMap["fast"] : _paramsMap["fastniji"];
            var paramsStr = ReplaceInteractionParams(json, nonce);
            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 全局切换 relax 模式
        /// </summary>
        /// <param name="nonce"></param>
        /// <param name="botType"></param>
        /// <returns></returns>
        public async Task<Message> RelaxAsync(string nonce, EBotType botType)
        {
            if (botType == EBotType.NIJI_JOURNEY && Account.EnableNiji != true)
            {
                return Message.Success("忽略提交，未开启 niji");
            }
            if (botType == EBotType.NIJI_JOURNEY && GlobalConfiguration.Setting.EnableConvertNijiToMj)
            {
                return Message.Success("忽略提交，已将 niji 转 mj 处理");
            }

            if (botType == EBotType.MID_JOURNEY && Account.EnableMj != true)
            {
                return Message.Success("忽略提交，未开启 mj");
            }

            var json = botType == EBotType.NIJI_JOURNEY ? _paramsMap["relax"] : _paramsMap["relaxniji"];
            var paramsStr = ReplaceInteractionParams(json, nonce);
            var obj = JObject.Parse(paramsStr);
            paramsStr = obj.ToString();
            return await PostJsonAndCheckStatusAsync(paramsStr);
        }

        /// <summary>
        /// 自动同步 Info Setting
        /// </summary>
        /// <param name="isClearCache"></param>
        /// <returns></returns>
        /// <exception cref="LogicException"></exception>
        public async Task<bool> SyncInfoSetting(bool isClearCache = false)
        {
            var success = false;
            var acc = Account;

            try
            {
                await using var lockHandle = await AdaptiveLock.LockAsync(acc.InfoLockKey, 30);
                if (!lockHandle.IsAcquired)
                {
                    Log.Warning("同步信息被锁定，跳过执行，ChannelId={0}", acc.ChannelId);
                    return false;
                }

                // 悠船立即同步，不缓存
                if (acc.IsYouChuan)
                {
                    success = await YmTaskService.SyncYouchuanInfo();
                    return success;
                }

                // 检查快速计数器是否存在，如果不存在则强制清理缓存并同步账号信息
                var hasFast = CounterHelper.HasFastTaskAvailableCount(acc.ChannelId);
                if (!hasFast)
                {
                    isClearCache = true;
                }

                // 官方账号且未调查过问卷时，则开启问卷自动处理
                // 或 dicord 账号有 cookie
                if (acc.IsOfficial || (acc.IsDiscord && !string.IsNullOrWhiteSpace(acc.Cookie)))
                {
                    if (!acc.OfficialHasSurveyed)
                    {
                        var survey = await YmTaskService.EnableSurveyAutoProcessAsync();
                        if (survey)
                        {
                            isClearCache = true;
                        }
                    }
                }

                var cacheKey = GetClearSyncInfoCacheKey(acc.ChannelId);
                var cacheValue = RedisHelper.Get<bool?>(cacheKey);

                // 不清理缓存，且有缓存时，直接返回成功
                if (!isClearCache && cacheValue == true)
                {
                    // 返回缓存数据
                    return true;
                }

                var now = DateTime.Now;

                var (m05key, m10key, m30key, m60key) = GetClearSyncInfoLimitKeys(acc.ChannelId);

                var m05value = RedisHelper.Get<int>(m05key);
                var m10value = RedisHelper.Get<int>(m10key);
                var m30value = RedisHelper.Get<int>(m30key);
                var m60value = RedisHelper.Get<int>(m60key);

                if (m05value >= 1 ||
                    m10value >= 2 ||
                    m30value >= 3 ||
                    m60value >= 5)
                {
                    Log.Warning("同步信息调用过于频繁，ChannelId={0}", acc.ChannelId);

                    // 返回缓存的结果或失败
                    return cacheValue ?? false;
                }

                // 清理缓存，或缓存不存在时，执行同步频率验证
                if (isClearCache || cacheValue != true)
                {
                    // 检查通过后才清除
                    RedisHelper.Instance.Del(cacheKey);
                }

                if (acc.IsOfficial)
                {
                    // 默认缓存 M-N, 如果快速用完则为降低同步频率为 X-Y
                    var cacheMinutes = Random.Shared.Next(180, 360);
                    if (hasFast && acc.FastExhausted)
                    {
                        cacheMinutes = Random.Shared.Next(360, 720);
                    }

                    // 未开启自动同步则缓存 1-2天
                    if (!GlobalConfiguration.Setting.EnableAutoSyncInfoSetting)
                    {
                        cacheMinutes = Random.Shared.Next(1440, 2880);
                    }

                    success = await RedisHelper.Instance.GetOrCreateAsync(cacheKey, async () =>
                    {
                        return await YmTaskService.SyncOfficialInfo();
                    }, TimeSpan.FromMinutes(cacheMinutes));
                }

                if (acc.IsDiscord)
                {
                    // 判断 ws 连接是否在线
                    if (Wss == null)
                    {
                        return false;
                    }

                    // 默认缓存 M-N, 如果快速用完则为降低同步频率为 X-Y
                    var cacheMinutes = Random.Shared.Next(180, 360);
                    if (hasFast && acc.FastExhausted)
                    {
                        cacheMinutes = Random.Shared.Next(360, 720);
                    }

                    // 未开启自动同步则缓存 1-2天
                    if (!GlobalConfiguration.Setting.EnableAutoSyncInfoSetting)
                    {
                        cacheMinutes = Random.Shared.Next(1440, 2880);
                    }

                    success = await RedisHelper.Instance.GetOrCreateAsync(cacheKey, async () =>
                    {
                        var sw = Stopwatch.StartNew();
                        if (Account.EnableMj == true)
                        {
                            try
                            {
                                var infoRes = await InfoAsync(SnowFlake.NextId(), EBotType.MID_JOURNEY);
                                if (infoRes.Code != ReturnCode.SUCCESS)
                                {
                                    throw new LogicException(infoRes.Description);
                                }
                                await Task.Delay(Random.Shared.Next(2500, 3500));

                                var settingRes = await SettingAsync(SnowFlake.NextId(), EBotType.MID_JOURNEY);
                                if (settingRes.Code != ReturnCode.SUCCESS)
                                {
                                    throw new LogicException(settingRes.Description);
                                }
                                await Task.Delay(Random.Shared.Next(2500, 3500));
                            }
                            catch (Exception ex)
                            {
                                _logger.Error(ex, "同步 MJ 信息异常，ChannelId={@0}", ChannelId);
                                return false;
                            }
                        }

                        if (Account.EnableNiji == true)
                        {
                            try
                            {
                                // 如果没有开启 NIJI 转 MJ
                                if (GlobalConfiguration.Setting.EnableConvertNijiToMj == false)
                                {
                                    var infoRes = await InfoAsync(SnowFlake.NextId(), EBotType.NIJI_JOURNEY);
                                    if (infoRes.Code != ReturnCode.SUCCESS)
                                    {
                                        throw new LogicException(infoRes.Description);
                                    }
                                    await Task.Delay(Random.Shared.Next(2500, 3500));

                                    var settingRes = await SettingAsync(SnowFlake.NextId(), EBotType.NIJI_JOURNEY);
                                    if (settingRes.Code != ReturnCode.SUCCESS)
                                    {
                                        throw new LogicException(settingRes.Description);
                                    }
                                    await Task.Delay(Random.Shared.Next(2500, 3500));
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.Error(ex, "同步 Niji 信息异常，ChannelId={@0}", ChannelId);
                                return false;
                            }
                        }
                        sw.Stop();

                        Log.Information("同步账号信息完成，ChannelId={0}，耗时 {1} ms", ChannelId, sw.ElapsedMilliseconds);

                        return true;
                    }, TimeSpan.FromMinutes(cacheMinutes));
                }

                RedisHelper.IncrBy(m05key, 1);
                RedisHelper.Expire(m05key, TimeSpan.FromHours(1));
                RedisHelper.IncrBy(m10key, 1);
                RedisHelper.Expire(m10key, TimeSpan.FromHours(1));
                RedisHelper.IncrBy(m30key, 1);
                RedisHelper.Expire(m30key, TimeSpan.FromHours(1));
                RedisHelper.IncrBy(m60key, 1);
                RedisHelper.Expire(m60key, TimeSpan.FromHours(1));

                return success;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "同步账号信息异常 {@0}", ChannelId);

                // 计数器累计失败次数，1小时超过 10 次禁用账号
                var limit = CounterHelper.IncrementAccountSyncFailure(acc.ChannelId);
                if (limit > 10)
                {
                    acc.Enable = false;
                    acc.DisabledReason = "同步失败超过限制";

                    _freeSql.Update<DiscordAccount>()
                        .Set(c => c.Enable, acc.Enable)
                        .Set(c => c.DisabledReason, acc.DisabledReason)
                        .Where(c => c.Id == acc.Id)
                        .ExecuteAffrows();
                    acc.ClearCache();

                    Log.Warning("账号 {@0} 同步失败超过限制，已自动禁用", acc.ChannelId);
                }

                Log.Error(ex, "同步账号信息异常 {@0}", acc.ChannelId);

                return false;
            }
            finally
            {
                // 记录今日最后同步时间和同步次数，count
                if (success)
                {
                    var count = CounterHelper.IncrementAccountSyncSuccess(ChannelId);

                    Log.Information("账号 {@0} 同步信息成功，今日同步次数 {@1}", ChannelId, count);
                }
            }
        }

        /// <summary>
        /// 清除同步缓存/同步频率 - 重连/停用/修改配置/修改令牌 时调用
        /// </summary>
        public void ClearSyncInfoCache()
        {
            var acc = Account;
            if (acc != null)
            {
                var cacheKey = GetClearSyncInfoCacheKey(acc.ChannelId);
                RedisHelper.Del(cacheKey);

                var (m05key, m10key, m30key, m60key) = GetClearSyncInfoLimitKeys(acc.ChannelId);
                RedisHelper.Del(m05key);
                RedisHelper.Del(m10key);
                RedisHelper.Del(m30key);
                RedisHelper.Del(m60key);

                CounterHelper.FastUsedClearSyncInfoFlag(acc.ChannelId);
            }
        }

        /// <summary>
        /// 获取清除同步缓存的 Key
        /// </summary>
        /// <param name="channelId"></param>
        /// <returns></returns>
        public static string GetClearSyncInfoCacheKey(string channelId)
        {
            return $"AccountSyncInfoCache:{channelId}";
        }

        /// <summary>
        /// 获取清除同步频率的 Key
        /// </summary>
        /// <param name="channelId"></param>
        /// <returns></returns>
        public static (string m05key, string m10key, string m30key, string m60key) GetClearSyncInfoLimitKeys(string channelId)
        {
            var now = DateTime.Now;
            var m05key = $"AccountSyncLimit:{now:yyyyMMddHH}_05m_{now.Minute / 5}:{channelId}";
            var m10key = $"AccountSyncLimit:{now:yyyyMMddHH}_10m_{now.Minute / 10}:{channelId}";
            var m30key = $"AccountSyncLimit:{now:yyyyMMddHH}_30m_{now.Minute / 30}:{channelId}";
            var m60key = $"AccountSyncLimit:{now:yyyyMMddHH}:{channelId}";
            return (m05key, m10key, m30key, m60key);
        }
    }

    /// <summary>
    /// 任务信息队列
    /// </summary>
    public class TaskInfoQueue
    {
        /// <summary>
        /// 任务信息
        /// </summary>
        public TaskInfo Info { get; set; }

        /// <summary>
        /// 请求功能
        /// </summary>
        public TaskInfoQueueFunction Function { get; set; }

        /// <summary>
        /// Action 操作请求参数
        /// </summary>
        public TaskInfoQueueActionParam ActionParam { get; set; }

        /// <summary>
        /// Action 操作请求参数
        /// </summary>
        public class TaskInfoQueueActionParam
        {
            /// <summary>
            /// 消息 ID
            /// </summary>
            public string MessageId { get; set; }

            /// <summary>
            /// 自定义
            /// </summary>
            public string CustomId { get; set; }

            /// <summary>
            ///
            /// </summary>
            public int MessageFlags { get; set; }

            /// <summary>
            ///
            /// </summary>
            public string Nonce { get; set; }

            /// <summary>
            /// 提交动作 DTO
            /// </summary>
            public SubmitActionDTO Dto { get; set; }

            /// <summary>
            /// 父级任务
            /// </summary>
            public TaskInfo TargetTask { get; set; }
        }

        /// <summary>
        /// Modal 操作请求参数
        /// </summary>
        public TaskInfoQueueModalParam ModalParam { get; set; }

        /// <summary>
        /// Modal 操作请求参数
        /// </summary>
        public class TaskInfoQueueModalParam
        {
            /// <summary>
            /// 自定义
            /// </summary>
            public string CustomId { get; set; }

            /// <summary>
            ///
            /// </summary>
            public int MessageFlags { get; set; }

            /// <summary>
            ///
            /// </summary>
            public string Nonce { get; set; }

            /// <summary>
            /// 提交动作 DTO
            /// </summary>
            public SubmitModalDTO Dto { get; set; }

            /// <summary>
            /// 父级任务
            /// </summary>
            public TaskInfo TargetTask { get; set; }
        }

        /// <summary>
        /// 自定义变焦任务 请求参数
        /// </summary>
        public TaskInfoQueueZoomParam ZoomParam { get; set; }

        /// <summary>
        /// 自定义变焦任务 请求参数
        /// </summary>
        public class TaskInfoQueueZoomParam
        {
            /// <summary>
            /// 自定义
            /// </summary>
            public string CustomId { get; set; }

            /// <summary>
            ///
            /// </summary>
            public string Nonce { get; set; }

            /// <summary>
            /// 模态消息 ID
            /// </summary>
            public string ModalMessageId { get; set; }
        }

        /// <summary>
        /// 局部重绘任务 请求参数
        /// </summary>
        public TaskInfoQueueInpaintParam InpaintParam { get; set; }

        /// <summary>
        /// 局部重绘任务 请求参数
        /// </summary>
        public class TaskInfoQueueInpaintParam
        {
            public string ModalCreateCustomId { get; set; }
            public string MaskBase64 { get; set; }
        }

        /// <summary>
        /// 图生文 -> 文生图 请求参数
        /// </summary>
        public TaskInfoQueuePicReaderParam PicReaderParam { get; set; }

        /// <summary>
        /// 图生文 -> 文生图 请求参数
        /// </summary>
        public class TaskInfoQueuePicReaderParam
        {
            /// <summary>
            /// 自定义
            /// </summary>
            public string CustomId { get; set; }

            /// <summary>
            ///
            /// </summary>
            public string Nonce { get; set; }

            public string ModalMessageId { get; set; }

            public EBotType BotType { get; set; }
        }

        /// <summary>
        /// 提示词解析器 请求参数
        /// </summary>
        public TaskInfoQueuePromptAnalyzerParam PromptAnalyzerParam { get; set; }

        /// <summary>
        /// 混合任务 请求参数
        /// </summary>
        public TaskInfoQueueRemixParam RemixParam { get; set; }

        /// <summary>
        /// 混图合成任务 请求参数
        /// </summary>

        public TaskInfoQueueBlendParam BlendParam { get; set; }

        /// <summary>
        /// 混图合成任务 请求参数
        /// </summary>
        public class TaskInfoQueueBlendParam
        {
            public List<string> FinalFileNames { get; set; } = [];

            public BlendDimensions Dimensions { get; set; }
        }

        /// <summary>
        /// 提示词解析器 请求参数
        /// </summary>
        public class TaskInfoQueuePromptAnalyzerParam
        {
            /// <summary>
            /// 自定义
            /// </summary>
            public string CustomId { get; set; }

            /// <summary>
            ///
            /// </summary>
            public string Nonce { get; set; }

            public EBotType BotType { get; set; }
            public string ModalMessageId { get; set; }
            public string Modal { get; set; }
        }

        /// <summary>
        /// 混合任务 请求参数
        /// </summary>
        public class TaskInfoQueueRemixParam
        {
            public TaskAction Action { get; set; }
            public string ModalMessageId { get; set; }
            public string Modal { get; set; }
            public string CustomId { get; set; }
            public string Nonce { get; set; }
            public EBotType BotType { get; set; }
        }
    }

    /// <summary>
    /// 提交请求功能
    /// </summary>
    public enum TaskInfoQueueFunction
    {
        /// <summary>
        /// 提交任务
        /// </summary>
        SUBMIT = 0,

        /// <summary>
        /// 变化任务
        /// </summary>
        ACTION = 1,

        /// <summary>
        /// 图生文任务
        /// </summary>
        DESCRIBE = 2,

        /// <summary>
        /// 混图合成任务
        /// </summary>
        BLEND = 3,

        /// <summary>
        /// 弹窗任务
        /// </summary>
        MODAL = 4,

        /// <summary>
        /// 刷新任务
        /// </summary>
        REFRESH = 5,

        ///// <summary>
        ///// 自定义变焦任务 - 仅Discord
        ///// </summary>
        //ZOOM,

        ///// <summary>
        ///// 局部重绘任务 - 仅Discord
        ///// </summary>
        //INPAINT,

        ///// <summary>
        ///// 图生文 -> 文生图 - 仅Discord
        ///// </summary>
        //PIC_READER,

        ///// <summary>
        ///// 提示词解析器 - 仅Discord
        ///// </summary>
        //PROMPT_ANALYZER,

        ///// <summary>
        ///// 混合任务 - 仅Discord
        ///// </summary>
        //REMIX,

        /// <summary>
        /// 提示词简化器 - 仅Discord
        /// </summary>
        SHORTEN = 10,

        /// <summary>
        /// 高级编辑 - 仅悠船/官网
        /// </summary>
        EDIT = 11,

        /// <summary>
        /// 高级转绘 - 仅悠船/官网
        /// </summary>
        RETEXTURE = 12,

        /// <summary>
        /// 视频生成 - 仅悠船/官网
        /// </summary>
        VIDEO = 13
    }
}