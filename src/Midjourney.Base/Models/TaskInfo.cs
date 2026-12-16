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

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FreeSql.DataAnnotations;
using Microsoft.Extensions.Caching.Memory;
using Midjourney.Base.Data;
using Midjourney.Base.Dto;
using Midjourney.Base.Util;
using MongoDB.Driver;
using Serilog;

namespace Midjourney.Base.Models
{
    /// <summary>
    /// 任务类，表示一个任务的基本信息。
    /// 索引说明：
    /// MySQL InnoDB 二级索引自动包含主键，显式加 Id 不影响
    /// PostgreSQL 二级索引不包含主键，排序分页索引必须包含 Id 以实现 Index Only Scan
    /// </summary>
    [Serializable]
    // ===== 纯过滤/查找索引 =====
    [Index("i_UserId", "UserId")]
    [Index("i_ClientIp", "ClientIp")]
    [Index("i_InstanceId", "InstanceId")]
    [Index("i_SubmitTime", "SubmitTime")]
    [Index("i_Status", "Status")]
    [Index("i_Action", "Action")]
    [Index("i_ParentId", "ParentId")]
    [Index("i_State", "State")]
    [Index("i_Mode", "Mode")]
    [Index("i_Nonce", "Nonce")]
    [Index("i_IsPartner", "IsPartner")]
    [Index("i_PartnerTaskId", "PartnerTaskId")]
    [Index("i_IsOfficial", "IsOfficial")]
    [Index("i_OfficialTaskId", "OfficialTaskId")]
    [Index("i_Status_SubmitTime_Mode_Action", "Status, SubmitTime, Mode, Action")]
    [Index("i_IsThirdParty", "IsThirdParty")]
    // ===== 排序分页索引（尾部追加 Id，兼容 MySQL 和 PostgreSQL）=====
    [Index("i_SubmitTime_Id", "SubmitTime,Id")]
    [Index("i_SubmitTime_Status_Id", "SubmitTime,Status,Id")]
    [Index("i_SubmitTime_UserId_Id", "SubmitTime,UserId,Id")]
    [Index("i_SubmitTime_InstanceId_Id", "SubmitTime,InstanceId,Id")]
    [Index("i_SubmitTime_Status_UserId_Id", "SubmitTime,Status,UserId,Id")]
    [Index("i_Status_SubmitTime_Mode_Action_Id", "Status,SubmitTime,Mode,Action,Id")]
    public class TaskInfo : DomainObject
    {
        /// <summary>
        /// Midjourney CDN 域名
        /// </summary>
        public const string MIDJOURNEY_CDN = "cdn.midjourney.com";

        /// <summary>
        /// 悠船 CDN 域名
        /// </summary>
        public const string YOUCHUAN_CDN = "youchuan-imagine.oss-cn-shanghai.aliyuncs.com";

        /// <summary>
        /// 悠船 CDN 域名2
        /// </summary>
        public const string YOUCHUAN_CDN2 = "imagine-cdn.youchuan.cn";

        /// <summary>
        /// 悠船内网 CDN 域名
        /// </summary>
        public const string YOUCHUAN_CDN_INTERNAL = "youchuan-imagine.oss-cn-shanghai-internal.aliyuncs.com";

        /// <summary>
        /// 悠船 CDN 域名前缀
        /// </summary>
        public const string YOUCHUAN_CDN_PREFIX = "youchuan-imagine.oss-cn-shanghai";

        ///// <summary>
        ///// 版本号匹配正则表达式。
        ///// </summary>
        //private const string VERSION_PATTERN = @"--(?<flag>v|niji)\s*(?<version>\d+(?:\.\d+)?)";

        ///// <summary>
        ///// 版本号匹配正则表达式实例。
        ///// </summary>
        //private static readonly Regex VersionRegex = new Regex(VERSION_PATTERN, RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public TaskInfo()
        {
        }

        /// <summary>
        /// 父级 ID
        /// </summary>
        public string ParentId { get; set; }

        /// <summary>
        /// bot 类型，mj(默认)或niji
        /// MID_JOURNEY | 枚举值: NIJI_JOURNEY
        /// </summary>
        public EBotType BotType { get; set; }

        /// <summary>
        /// 真实的 bot 类型，mj(默认)或niji
        /// MID_JOURNEY | 枚举值: NIJI_JOURNEY
        /// 当开启 niji 转 mj 时，这里记录的是 mj bot
        /// </summary>
        public EBotType? RealBotType { get; set; }

        /// <summary>
        /// 绘画用户 ID
        /// </summary>
        public string UserId { get; set; }

        /// <summary>
        /// 白名单用户（加入白名单不受限流控制）
        /// </summary>
        public bool IsWhite { get; set; } = false;

        /// <summary>
        /// 提交作业的唯一ID。
        /// </summary>
        public string Nonce { get; set; }

        /// <summary>
        /// 与 MJ 交互成功后消息 ID。
        /// INTERACTION_SUCCESS
        /// </summary>
        public string InteractionMetadataId { get; set; }

        /// <summary>
        /// 消息 ID（MJ 消息 ID，Nonce 与 MessageId 对应）
        /// 最终消息 ID
        /// </summary>
        public string MessageId { get; set; }

        /// <summary>
        /// Remix 模式时，返回的消息 ID
        /// Remix Modal 消息 ID
        /// </summary>
        public string RemixModalMessageId { get; set; }

        /// <summary>
        /// 表示是否为 Remix 自动提交任务
        /// </summary>
        public bool RemixAutoSubmit { get; set; }

        /// <summary>
        /// Remix 模式，处于弹窗模式中时
        /// </summary>
        public bool RemixModaling { get; set; }

        /// <summary>
        /// 账号实例 ID = 账号渠道 ID = ChannelId
        /// </summary>
        public string InstanceId { get; set; }

        /// <summary>
        /// 子频道 ID
        /// </summary>
        public string SubInstanceId { get; set; }

        /// <summary>
        /// 消息 ID
        /// 创建消息 ID -> 进度消息 ID -> 完成消息 ID
        /// </summary>
        [JsonMap]
        public List<string> MessageIds { get; set; } = new List<string>();

        /// <summary>
        /// 任务类型。
        /// </summary>
        public TaskAction? Action { get; set; }

        /// <summary>
        /// 任务状态。
        /// </summary>
        public TaskStatus? Status { get; set; }

        /// <summary>
        /// 是否已完成
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        [Column(IsIgnore = true)]
        public bool IsCompleted => Status == TaskStatus.SUCCESS || Status == TaskStatus.FAILURE || Status == TaskStatus.CANCEL;

        /// <summary>
        /// 提示词。
        /// </summary>
        [Column(StringLength = -1)]
        public string Prompt { get; set; }

        /// <summary>
        /// 提示词（英文）。
        /// </summary>
        [Column(StringLength = -1)]
        public string PromptEn { get; set; }

        /// <summary>
        /// 提示词（由 mj 返回的完整提示词）
        /// </summary>
        [Column(StringLength = -1)]
        public string PromptFull { get; set; }

        /// <summary>
        /// 任务描述。
        /// </summary>
        [Column(StringLength = -1)]
        public string Description { get; set; }

        /// <summary>
        /// 语言参数，如 zh 或 zh_cn 表示需要将结果翻译为中文
        /// </summary>
        [Column(StringLength = 20)]
        public string Language { get; set; }

        /// <summary>
        /// 自定义参数。
        /// </summary>
        public string State { get; set; }

        /// <summary>
        /// 提交时间。
        /// </summary>
        public long? SubmitTime { get; set; }

        /// <summary>
        /// 开始执行时间。
        /// </summary>
        public long? StartTime { get; set; }

        /// <summary>
        /// 结束时间。
        /// </summary>
        public long? FinishTime { get; set; }

        /// <summary>
        /// 图片URL。
        /// </summary>
        [Column(StringLength = 1024)]
        public string ImageUrl { get; set; }

        /// <summary>
        /// 基础图片 URL/垫图 URL
        /// </summary>
        [Column(StringLength = 1024)]
        public string BaseImageUrl { get; set; }

        /// <summary>
        /// 图像URL列表
        /// </summary>
        [JsonMap]
        public List<TaskInfoImageUrl> ImageUrls { get; set; }

        /// <summary>
        /// 缩略图 url
        /// </summary>
        [Column(StringLength = 1024)]
        public string ThumbnailUrl { get; set; }

        /// <summary>
        /// 任务进度。
        /// </summary>
        public string Progress { get; set; }

        /// <summary>
        /// 失败原因。
        /// </summary>
        [Column(StringLength = -1)]
        public string FailReason { get; set; }

        /// <summary>
        /// 是否已经重试 AI 审核
        /// </summary>
        public bool HasAIReviewRetried { get; set; }

        /// <summary>
        /// 是否为第三方任务
        /// </summary>
        public bool IsThirdParty { get; set; }

        /// <summary>
        /// 是否为悠船任务
        /// </summary>
        public bool IsPartner { get; set; }

        /// <summary>
        /// 是否为悠船放松模式任务
        /// </summary>
        public bool IsPartnerRelax => IsPartner && Mode == GenerationSpeedMode.RELAX;

        /// <summary>
        /// 悠船任务 ID
        /// </summary>
        public string PartnerTaskId { get; set; }

        /// <summary>
        /// 悠船任务
        /// </summary>
        [JsonMap]
        public YouChuanTask PartnerTaskInfo { get; set; }

        /// <summary>
        /// 是否为官方任务
        /// </summary>
        public bool IsOfficial { get; set; }

        /// <summary>
        /// 官方任务 ID
        /// </summary>
        public string OfficialTaskId { get; set; }

        /// <summary>
        /// 官方任务
        /// </summary>
        [JsonMap]
        public OfficialJobStatus OfficialTaskInfo { get; set; }

        /// <summary>
        /// 是否为 Discord 账号
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Column(IsIgnore = true)]
        public bool IsDiscord => !IsOfficial && !IsPartner;

        /// <summary>
        /// 按钮
        /// </summary>
        [JsonMap]
        public List<CustomComponentModel> Buttons { get; set; } = new List<CustomComponentModel>();

        /// <summary>
        /// 任务的显示信息。
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Newtonsoft.Json.JsonIgnore]
        [Column(IsIgnore = true)]
        public Dictionary<string, object> Displays
        {
            get
            {
                var dic = new Dictionary<string, object>();

                // 状态
                dic["status"] = Status.ToString();

                // 转为可视化时间
                dic["submitTime"] = SubmitTime?.ToDateTimeString();
                dic["startTime"] = StartTime?.ToDateTimeString();
                dic["finishTime"] = FinishTime?.ToDateTimeString();

                // 行为
                dic["action"] = Action.ToString();

                // discord 实例 ID
                dic["discordInstanceId"] = Properties.ContainsKey("discordInstanceId") ? Properties["discordInstanceId"] : "";

                return dic;
            }
        }

        /// <summary>
        /// 任务的种子。
        /// </summary>
        public string Seed { get; set; }

        /// <summary>
        /// 种子错误信息，如果获取种子失败时记录错误原因。
        /// </summary>
        public string SeedError { get; set; }

        /// <summary>
        /// Seed 消息 ID
        /// </summary>
        public string SeedMessageId { get; set; }

        /// <summary>
        /// 绘图任务客户的 IP 地址
        /// </summary>
        public string ClientIp { get; set; }

        /// <summary>
        /// 图片 ID / 图片 hash
        /// </summary>
        public string JobId { get; set; }

        /// <summary>
        /// 是否为 replicate 任务
        /// </summary>
        public bool IsReplicate { get; set; }

        /// <summary>
        /// 人脸源图片
        /// </summary>
        [Column(StringLength = 1024)]
        public string ReplicateSource { get; set; }

        /// <summary>
        /// 目标图片/目标视频
        /// </summary>
        [Column(StringLength = 1024)]
        public string ReplicateTarget { get; set; }

        /// <summary>
        /// 当前绘画的速度模式，选择实例时确定速度，最终速度由任务成功后确定
        /// 1、变化任务时，默认取父级的速度模式
        /// 2、如果任务成功后，依然没有速度，则默认为 FAST
        /// </summary>
        public GenerationSpeedMode? Mode { get; set; }

        /// <summary>
        /// 客户请求的速度模式，期望的第一速度
        /// 在创建任务时就确定了
        /// </summary>
        public GenerationSpeedMode? RequestMode { get; set; }

        /// <summary>
        /// 账号过滤
        /// </summary>
        [JsonMap]
        public AccountFilter AccountFilter { get; set; }

        /// <summary>
        /// 原始内容 - 获取图片的 URL
        /// </summary>
        [Column(StringLength = 1024)]
        public string Url { get; set; }

        /// <summary>
        /// 原始内容 - 获取图片的代理 URL
        /// </summary>
        [Column(StringLength = 1024)]
        public string ProxyUrl { get; set; }

        /// <summary>
        /// 原始内容 - 图片高度
        /// </summary>
        public int? Height { get; set; }

        /// <summary>
        /// 原始内容 - 图片宽度
        /// </summary>
        public int? Width { get; set; }

        /// <summary>
        /// 原始内容 - 图片大小
        /// </summary>
        public long? Size { get; set; }

        /// <summary>
        /// 原始内容 - 内容类型
        /// </summary>
        [Column(StringLength = 200)]
        public string ContentType { get; set; }

        /// <summary>
        /// 原始内容 - 图片宽度
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Column(IsIgnore = true)]
        public int? ImageHeight => Height;

        /// <summary>
        /// 原始内容 - 图片高度
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Column(IsIgnore = true)]
        public int? ImageWidth => Width;

        ///// <summary>
        ///// 获取当前绘图的速度模式
        ///// </summary>
        ///// <returns></returns>
        //public GenerationSpeedMode? GetMode()
        //{
        //    // 如果自身有速度模式
        //    if (Mode != null)
        //    {
        //        return Mode;
        //    }

        //    // 如果过滤参数中有速度模式，则直接返回
        //    if (AccountFilter != null && AccountFilter.Modes?.Count > 0)
        //    {
        //        return AccountFilter.Modes.FirstOrDefault();
        //    }

        //    if (!string.IsNullOrWhiteSpace(Prompt))
        //    {
        //        // 解析提示词
        //        var prompt = Prompt.ToLower();

        //        // 解析速度模式
        //        if (prompt.Contains("--fast"))
        //        {
        //            return GenerationSpeedMode.FAST;
        //        }
        //        else if (prompt.Contains("--relax"))
        //        {
        //            return GenerationSpeedMode.RELAX;
        //        }
        //        else if (prompt.Contains("--turbo"))
        //        {
        //            return GenerationSpeedMode.TURBO;
        //        }
        //        else
        //        {
        //            return null;
        //        }
        //    }

        //    return null;
        //}

        ///// <summary>
        ///// 获取当前绘图的速度模式字符串表示。
        ///// </summary>
        ///// <returns></returns>
        //public string GetModeString()
        //{
        //    return Mode switch
        //    {
        //        GenerationSpeedMode.FAST => "fast",
        //        GenerationSpeedMode.RELAX => "relax",
        //        GenerationSpeedMode.TURBO => "turbo",
        //        _ => "relax"
        //    };
        //}

        /// <summary>
        /// 视频生成原始图像URL
        /// </summary>
        public string VideoGenOriginImageUrl { get; set; }

        /// <summary>
        /// 视频时长 s
        /// </summary>
        public int? VideoDuration { get; set; }

        /// <summary>
        /// 视频帧数
        /// </summary>
        public int? FrameCount { get; set; }

        /// <summary>
        /// 视频URL。
        /// </summary>
        [Column(StringLength = 1024)]
        public string VideoUrl { get; set; }

        /// <summary>
        /// 视频列表
        /// </summary>
        [JsonMap]
        public List<TaskInfoVideoUrl> VideoUrls { get; set; }

        /// <summary>
        /// 耗时
        /// </summary>
        [LiteDB.BsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        [Column(IsIgnore = true)]
        public string UseTime
        {
            get
            {
                if (StartTime.HasValue && FinishTime.HasValue)
                {
                    var duration = FinishTime.Value - StartTime.Value;
                    if (duration < 0)
                    {
                        duration = 0; // 确保不会出现负数
                    }

                    return $"{duration / 1000.0:F2} s";
                }
                return "-";
            }
        }

        /// <summary>
        /// 版本
        /// v 1, v 2, v 3, v 4, v 5, v 5.1, v 5.2, v 6, v 6.1, v 7
        /// niji 4, niji 5, niji 6
        /// </summary>
        public string Version { get; set; }

        /// <summary>
        /// 存储选项（私人定制）
        /// 请求头 x-storage-options: 1 | 2, 1: 返回官方链接, 2: 返回合作商链接
        /// </summary>
        public EStorageOption? StorageOption { get; set; }

        /// <summary>
        /// 视频分辨率类型
        /// 取值：vid_1.1_i2v_480 | vid_1.1_i2v_720
        /// SD: vid_1.1_i2v_480
        /// HD: vid_1.1_i2v_720
        /// </summary>
        public string VideoType { get; set; }

        /// <summary>
        /// 是否为高清视频
        /// </summary>
        public bool IsHdVideo => VideoType == "vid_1.1_i2v_720";

        // ------------------------------------- 方法 --------------------------------------

        /// <summary>
        /// 应用输出链接替换规则
        /// 当上游任务进度中、完成时，将最终提示词、prompt、promptEn 以及结果图片/视频中的链接替换为指定链接
        /// </summary>
        /// <returns>当前任务</returns>
        public TaskInfo ApplyOutputLinkReplaceRules()
        {
            var setting = GlobalConfiguration.Setting;
            if (setting?.ConvertPromptOutputLinkReplaceRules == null || setting.ConvertPromptOutputLinkReplaceRules.Count == 0)
            {
                return this;
            }

            // 提示词
            Prompt = setting.ReplaceOutputLinkRules(Prompt);
            PromptEn = setting.ReplaceOutputLinkRules(PromptEn);
            PromptFull = setting.ReplaceOutputLinkRules(PromptFull);
            Description = setting.ReplaceOutputLinkRules(Description);

            // 最终提示词
            var finalPrompt = GetProperty<string>(Constants.TASK_PROPERTY_FINAL_PROMPT, default);
            if (!string.IsNullOrWhiteSpace(finalPrompt))
            {
                SetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, setting.ReplaceOutputLinkRules(finalPrompt));
            }

            // 结果链接
            ImageUrl = setting.ReplaceOutputLinkRules(ImageUrl);
            ThumbnailUrl = setting.ReplaceOutputLinkRules(ThumbnailUrl);
            Url = setting.ReplaceOutputLinkRules(Url);
            ProxyUrl = setting.ReplaceOutputLinkRules(ProxyUrl);
            VideoUrl = setting.ReplaceOutputLinkRules(VideoUrl);
            VideoGenOriginImageUrl = setting.ReplaceOutputLinkRules(VideoGenOriginImageUrl);

            if (ImageUrls != null)
            {
                foreach (var item in ImageUrls)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    item.Url = setting.ReplaceOutputLinkRules(item.Url);
                    item.Thumbnail = setting.ReplaceOutputLinkRules(item.Thumbnail);
                }
            }

            if (VideoUrls != null)
            {
                foreach (var item in VideoUrls)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    item.Url = setting.ReplaceOutputLinkRules(item.Url);
                    item.Thumbnail = setting.ReplaceOutputLinkRules(item.Thumbnail);
                }
            }

            return this;
        }

        /// <summary>
        /// 异步保存成功（自动设置完成）
        /// </summary>
        /// <returns></returns>
        public async Task SuccessAsync()
        {
            try
            {
                // 保存图片
                await StorageHelper.DownloadFile(this);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存图片失败 {@0}", ImageUrl);
            }

            SuccessUpdate();
        }

        /// <summary>
        /// 更新后的操作
        /// </summary>
        private void SuccessUpdate()
        {
            // 调整图片 ACTION
            // 如果是 show 时
            if (Action == TaskAction.SHOW)
            {
                // 根据 buttons 调整
                if (Buttons.Count > 0)
                {
                    // U1
                    if (Buttons.Any(x => x.CustomId?.Contains("MJ::JOB::upsample::1") == true))
                    {
                        Action = TaskAction.IMAGINE;
                    }
                    // 局部重绘说明是放大
                    else if (Buttons.Any(x => x.CustomId?.Contains("MJ::Inpaint::") == true))
                    {
                        Action = TaskAction.UPSCALE;
                    }
                    // MJ::Job::PicReader
                    else if (Buttons.Any(x => x.CustomId?.Contains("MJ::Job::PicReader") == true))
                    {
                        Action = TaskAction.DESCRIBE;
                    }
                }
            }

            // 根据最终提示词更新速度模式
            var finalPrompt = GetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, "");

            // 是否开启 discord 防撞图机制
            // 移除原有的 seed 参数
            if (!string.IsNullOrWhiteSpace(Seed)
                && IsDiscord
                && GlobalConfiguration.Setting.EnableDiscordAppendSeed)
            {
                finalPrompt = finalPrompt?.RemoveSeed();
                PromptFull = PromptFull?.RemoveSeed();
                Prompt = Prompt?.RemoveSeed();
                PromptEn = PromptEn?.RemoveSeed();

                SetProperty(Constants.TASK_PROPERTY_MESSAGE_CONTENT,
                    GetProperty<string>(Constants.TASK_PROPERTY_MESSAGE_CONTENT, default)?.RemoveSeed());
            }

            if (!string.IsNullOrWhiteSpace(finalPrompt))
            {
                // 解析提示词
                var prompt = finalPrompt.ToLower();

                // 解析速度模式
                if (prompt.Contains("--fast", StringComparison.OrdinalIgnoreCase))
                {
                    Mode = GenerationSpeedMode.FAST;
                }
                else if (prompt.Contains("--relax", StringComparison.OrdinalIgnoreCase))
                {
                    Mode = GenerationSpeedMode.RELAX;
                }
                else if (prompt.Contains("--turbo", StringComparison.OrdinalIgnoreCase))
                {
                    Mode = GenerationSpeedMode.TURBO;
                }

                Version = GetVersion(finalPrompt);

                SetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, finalPrompt);
            }

            // 如果没有解析到，则使用默认值
            if (Mode == null)
            {
                Mode = GenerationSpeedMode.FAST;
            }

            // 如果开启了保持速度模式，且速度模式不一致时，替换提示词 RequestMode
            var setting = GlobalConfiguration.Setting;
            if (Mode != RequestMode && setting.PrivateKeepFinalPromptRequestSpeedMode)
            {
                finalPrompt = finalPrompt.RemoveSpeedMode();

                if (RequestMode != null)
                {
                    finalPrompt = finalPrompt.AppendSpeedMode(RequestMode.Value);
                }

                SetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, finalPrompt);
            }

            // 最后才设置完成时间和状态
            FinishTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            Status = TaskStatus.SUCCESS;
            Progress = "100%";

            // 填充官方 CDN 图片和视频链接
            if (setting.EnableFillOfficialCdn)
            {
                // 为IMAGINE类型任务或包含upsample按钮的任务生成图片URL数组
                bool shouldGenerateImageUrls = false;
                int batchSize = GetVideoBatchSize();

                // 检查是否为IMAGINE类型任务
                if (Action == TaskAction.IMAGINE && !string.IsNullOrWhiteSpace(JobId))
                {
                    shouldGenerateImageUrls = true;
                }
                // 检查buttons中是否包含upsample相关的customId
                else if (!string.IsNullOrWhiteSpace(JobId) && Buttons?.Any(x => x.CustomId?.Contains("MJ::JOB::upsample::") == true) == true)
                {
                    shouldGenerateImageUrls = true;
                }

                if (shouldGenerateImageUrls && (ImageUrls == null || ImageUrls.Count <= 0))
                {
                    ImageUrls = new List<TaskInfoImageUrl>();
                    for (int i = 0; i < batchSize; i++)
                    {
                        ImageUrls.Add(new TaskInfoImageUrl
                        {
                            Url = $"https://cdn.midjourney.com/{JobId}/0_{i}.png",
                            Thumbnail = $"https://cdn.midjourney.com/{JobId}/0_{i}_640_N.webp",
                        });
                    }
                }

                // 为VIDEO和VIDEO_EXTEND类型任务生成视频URL数组
                if ((VideoUrls == null || VideoUrls.Count <= 0) && Action == TaskAction.VIDEO && !string.IsNullOrWhiteSpace(JobId))
                {
                    // VideoUrl直接使用现有的ImageUrl（ImageUrl本身就是视频链接）
                    VideoUrl = ImageUrl;

                    VideoUrls = new List<TaskInfoVideoUrl>();
                    ImageUrls = new List<TaskInfoImageUrl>(); // 同时同步到imageUrls

                    for (int i = 0; i < batchSize; i++)
                    {
                        var videoUrl = $"https://cdn.midjourney.com/video/{JobId}/0_{i}.mp4";
                        //var webpUrl = $"https://cdn.midjourney.com/{JobId}/0_{i}.webp";
                        var thumbnailUrl = $"https://cdn.midjourney.com/{JobId}/0_{i}_640_N.webp";

                        // VideoUrls和ImageUrls都存储相同的视频URL，通过相同索引对应
                        VideoUrls.Add(new TaskInfoVideoUrl
                        {
                            Url = videoUrl,
                            Thumbnail = thumbnailUrl,
                        });

                        ImageUrls.Add(new TaskInfoImageUrl
                        {
                            Url = videoUrl,
                            Thumbnail = thumbnailUrl,
                        });
                    }
                }
            }

            try
            {
                // 如果 language 是 zh 或 zh_cn 且配置了翻译服务，则翻译结果
                var translateService = GlobalConfiguration.TranslateService;
                if (IsChineseLanguage(Language)
                    && !string.IsNullOrWhiteSpace(finalPrompt)
                    && translateService != null)
                {
                    var translatedPrompt = translateService.TranslateToChinese(finalPrompt);
                    if (!string.IsNullOrWhiteSpace(translatedPrompt))
                    {
                        Prompt = translatedPrompt;
                        PromptFull = translatedPrompt;

                        // 更新 properties 里的 finalPrompt 为翻译后的中文
                        SetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, translatedPrompt);

                        Log.Information("DESCRIBE 任务结果已翻译为中文: TaskId={@0}, Prompt={@1}", Id, translatedPrompt);
                    }
                    else
                    {
                        // 如果翻译返回空值，至少设置 Prompt 为原文，避免 Prompt 为空
                        Prompt = finalPrompt;
                        PromptFull = finalPrompt;
                        Log.Warning("DESCRIBE 任务翻译返回空值，使用原文: TaskId={TaskId}", Id);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "处理 DESCRIBE 翻译任务失败: TaskId={TaskId}", Id);
            }

            UpdateUserDrawCount(true);
        }

        /// <summary>
        /// 获取视频批量处理数量
        /// </summary>
        /// <returns></returns>
        public int GetVideoBatchSize()
        {
            string promptSource = PromptFull;

            if (string.IsNullOrWhiteSpace(promptSource))
            {
                promptSource = !string.IsNullOrWhiteSpace(PromptEn) ? PromptEn : Prompt;
            }

            return GetVideoBatchSize(promptSource);
        }

        /// <summary>
        /// 获取视频批量处理数量
        /// </summary>
        /// <returns></returns>
        public static int GetVideoBatchSize(string promptSource)
        {
            if (!string.IsNullOrWhiteSpace(promptSource))
            {
                var match = Regex.Match(promptSource, @"--bs\s+(\d+)", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var batchSize))
                {
                    if (batchSize >= 1 && batchSize <= 4)
                    {
                        return batchSize;
                    }
                }
            }

            return 4;
        }

        /// <summary>
        /// 官方任务执行失败处理 - 自动处理违规词将违规词自动添加到词库
        /// </summary>
        /// <param name="reason"></param>
        /// <param name="banWord"></param>
        public void Fail(string reason, string banWord)
        {
            if (!string.IsNullOrWhiteSpace(banWord))
            {
                try
                {
                    var setting = GlobalConfiguration.Setting;
                    if (setting.EnableAutoCollectOfficialBannedWords)
                    {
                        var fsql = FreeSqlHelper.FreeSql;
                        if (fsql != null)
                        {
                            var bannedWords = fsql.Select<BannedWord>().ToList()
                                .SelectMany(c => c.Keywords)
                                .ToList() ?? [];

                            if (!bannedWords.Contains(banWord))
                            {
                                var obw = fsql.Select<BannedWord>().Where(c => c.Id == Constants.OFFICIAL_DEFAULT_BANNED_WORD_ID).First();
                                if (obw == null)
                                {
                                    obw = new BannedWord()
                                    {
                                        Id = Constants.OFFICIAL_DEFAULT_BANNED_WORD_ID,
                                        Name = "官方默认违规词库",
                                        Keywords = [banWord],
                                        Enable = true,
                                        Weight = 1,
                                    };
                                }
                                else
                                {
                                    if (!obw.Keywords.Contains(banWord))
                                    {
                                        obw.Keywords.Add(banWord);
                                    }
                                }

                                fsql.Save(obw);

                                AdaptiveCache.Remove("bannedWords");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "自动添加违规词失败: {@0}", banWord);
                }
            }

            Fail(reason);
        }

        /// <summary>
        /// 任务失败。
        /// </summary>
        /// <param name="reason">失败原因。</param>
        public void Fail(string reason)
        {
            if (reason?.Length > 4000)
            {
                reason = reason.Substring(0, 4000); // 限制失败原因长度
            }

            if (!string.IsNullOrWhiteSpace(reason))
            {
                if (reason.Contains("Banned prompt detected", StringComparison.OrdinalIgnoreCase)
                    || reason.Contains("Image denied", StringComparison.OrdinalIgnoreCase))
                {
                    // 触发提示提示词封锁
                    var band = GlobalConfiguration.Setting?.BannedLimiting;
                    var cache = GlobalConfiguration.MemoryCache;

                    // 记录累计触发次数
                    if (band?.Enable == true && cache != null)
                    {
                        if (!string.IsNullOrWhiteSpace(UserId))
                        {
                            // user band
                            var bandKey = $"banned:{DateTime.Now.Date:yyyyMMdd}:{UserId}";
                            cache.TryGetValue(bandKey, out int limit);
                            limit++;
                            cache.Set(bandKey, limit, TimeSpan.FromDays(1));
                        }

                        if (true)
                        {
                            // ip band
                            var bandKey = $"banned:{DateTime.Now.Date:yyyyMMdd}:{ClientIp}";
                            cache.TryGetValue(bandKey, out int limit);
                            limit++;
                            cache.Set(bandKey, limit, TimeSpan.FromDays(1));
                        }
                    }
                }
            }

            UpdateUserDrawCount(false);

            FinishTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            Status = TaskStatus.FAILURE;
            FailReason = reason;
            Progress = "";
        }

        /// <summary>
        /// 统计用户绘图次数。
        /// </summary>
        public void UpdateUserDrawCount(bool success)
        {
            try
            {
                CounterHelper.TaskCompleteIncrement(this, success);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "统计绘图次数失败");
            }
        }

        /// <summary>
        /// 放大后的操作按钮
        /// </summary>
        public void OnUpscaleButtons(string id, int index, string prompt)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            // 清除现有按钮
            Buttons.Clear();

            var version = GetVersion(prompt);

            // 原生高清（--hd）出图已是 2K，悠船不允许再次放大，避免展示无效的 Upscale 按钮
            var isHdPrompt = MjPromptParser.Parse(prompt).IsHdMode;

            // 高清按钮
            if (!isHdPrompt)
            {
                var upscaleButtons = CustomComponentModel.CreateUpscaleButtons(this, id, index, version);
                if (upscaleButtons?.Count > 0)
                {
                    Buttons.AddRange(upscaleButtons);
                }
            }

            // 变化按钮
            var varyButtons = CustomComponentModel.CreateVaryButtons(id, index, version);
            if (varyButtons?.Count > 0)
            {
                Buttons.AddRange(varyButtons);
            }

            // 缩放按钮
            var zoomButtons = CustomComponentModel.CreateZoomButtons(id, index, version);
            if (zoomButtons?.Count > 0)
            {
                Buttons.AddRange(zoomButtons);
            }

            // 延展按钮
            var panButtons = CustomComponentModel.CreatePanButtons(id, index, version);
            if (panButtons?.Count > 0)
            {
                Buttons.AddRange(panButtons);
            }

            // 视频操作按钮
            // 开启视频绘图，放大时，增加视频操作
            if (Action == TaskAction.UPSCALE && GlobalConfiguration.Setting.EnableVideo)
            {
                var videoButtons = CustomComponentModel.CreateAnimateButtons(id, index);
                if (videoButtons?.Count > 0)
                {
                    Buttons.AddRange(videoButtons);
                }
            }

            // 重绘按钮
            Buttons.Add(CustomComponentModel.CreateRerollButtons(id));
        }

        /// <summary>
        /// 高清后的操作按钮
        /// </summary>
        public void OnUpscale2xButtons(string id, int index, string prompt)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            // 清除现有按钮
            Buttons.Clear();

            var version = GetVersion(prompt);

            // 原生高清（--hd）出图已是 2K，悠船不允许再次放大，避免展示无效的 Upscale 按钮
            var isHdPrompt = MjPromptParser.Parse(prompt).IsHdMode;

            // 高清按钮
            if (!isHdPrompt)
            {
                var upscaleButtons = CustomComponentModel.CreateUpscaleButtons(this, id, index, version);
                if (upscaleButtons?.Count > 0)
                {
                    Buttons.AddRange(upscaleButtons);
                }
            }

            // 变化按钮
            var varyButtons = CustomComponentModel.CreateVaryButtons(id, index, version);
            if (varyButtons?.Count > 0)
            {
                Buttons.AddRange(varyButtons);
            }

            // 缩放按钮
            var zoomButtons = CustomComponentModel.CreateZoomButtons(id, index, version);
            if (zoomButtons?.Count > 0)
            {
                Buttons.AddRange(zoomButtons);
            }

            // 延展按钮
            var panButtons = CustomComponentModel.CreatePanButtons(id, index, version);
            if (panButtons?.Count > 0)
            {
                Buttons.AddRange(panButtons);
            }

            // 视频按钮
            var videoButtons = CustomComponentModel.CreateAnimateButtons(id, index);
            if (videoButtons?.Count > 0)
            {
                Buttons.AddRange(videoButtons);
            }

            // 重绘按钮
            Buttons.Add(CustomComponentModel.CreateRerollButtons(id));
        }

        /// <summary>
        /// 设置视频放大按钮。
        /// </summary>
        public void SetVideoUpscaleButtons(string id, int videoCount = 4)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            Buttons.Clear();

            for (int i = 1; i <= videoCount; i++)
            {
                Buttons.Add(new CustomComponentModel
                {
                    CustomId = $"MJ::JOB::video_virtual_upscale::{i}::{id}",
                    Label = $"U{i}",
                    Emoji = "",
                    Style = 2,
                    Type = 2
                });
            }

            // 增加重绘按钮
            Buttons.Add(CustomComponentModel.CreateRerollButtons(id));
        }

        /// <summary>
        /// 设置视频扩展动作操作按钮
        /// </summary>
        /// <param name="id"></param>
        public void SetVideoExtendButtons(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            Buttons.Clear();

            Buttons.Add(new CustomComponentModel
            {
                CustomId = $"MJ::JOB::animate_high_extend::1::{id}",
                Label = "Extend (High motion)",
                Emoji = "🎞️",
                Style = 2,
                Type = 2
            });

            Buttons.Add(new CustomComponentModel
            {
                CustomId = $"MJ::JOB::animate_low_extend::1::{id}",
                Label = "Extend (Low motion)",
                Emoji = "🎞️",
                Style = 2,
                Type = 2
            });
        }

        /// <summary>
        /// 判断请求语言是否为中文（zh / zh_cn，忽略大小写）。
        /// </summary>
        /// <param name="language">请求传入的 language，可能为 null 或空</param>
        /// <returns>为 zh 或 zh_cn 时返回 true</returns>
        public static bool IsChineseLanguage(string language)
        {
            return string.Equals(language, "zh", StringComparison.OrdinalIgnoreCase)
                || string.Equals(language, "zh_cn", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 设置描述按钮。
        /// </summary>
        /// <param name="result"></param>
        public void SetDescribeButtions(string[] result)
        {
            if (result == null || result.Length <= 0)
                return;

            // emoji 转换
            // https://tw.piliapp.com/emoji/list/
            // https://www.ifreesite.com/unicode/

            var json = """
                        [
                          {
                            "customId": "MJ::Job::PicReader::1",
                            "emoji": "\u0031\uFE0F\u20E3",
                            "label": "",
                            "style": 2,
                            "type": 2
                          },
                          {
                            "customId": "MJ::Job::PicReader::2",
                            "emoji": "\u0032\uFE0F\u20E3",
                            "label": "",
                            "style": 2,
                            "type": 2
                          },
                          {
                            "customId": "MJ::Job::PicReader::3",
                            "emoji": "\u0033\uFE0F\u20E3",
                            "label": "",
                            "style": 2,
                            "type": 2
                          },
                          {
                            "customId": "MJ::Job::PicReader::4",
                            "emoji": "\u0034\uFE0F\u20E3",
                            "label": "",
                            "style": 2,
                            "type": 2
                          },
                          {
                            "customId": "MJ::Picread::Retry",
                            "emoji": "\u1F504",
                            "label": "",
                            "style": 2,
                            "type": 2
                          }
                        ]
                        """;

            try
            {
                // 反序列化 JSON 并添加到按钮列表
                var buttons = System.Text.Json.JsonSerializer.Deserialize<List<CustomComponentModel>>(json, new System.Text.Json.JsonSerializerOptions()
                {
                    // 忽略大小写
                    PropertyNameCaseInsensitive = true,
                });
                if (buttons != null)
                {
                    Buttons.Clear();
                    Buttons.AddRange(buttons);
                }

                // 设置描述结果
                for (int i = 0; i < result.Length; i++)
                {
                    if (i < Buttons.Count)
                    {
                        Buttons[i].Label = result[i];
                    }
                }

                // 移除 label 为空的 button
                Buttons.RemoveAll(c => string.IsNullOrWhiteSpace(c.Label));

                foreach (var item in Buttons)
                {
                    item.Label = "";
                }

                PromptEn = string.Join("\r\n", result);
                SetProperty(Constants.TASK_PROPERTY_FINAL_PROMPT, string.Join("\r\n", result));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "设置描述按钮失败，JSON 解析错误");
            }
        }

        /// <summary>
        /// 获取版本
        /// </summary>
        /// <param name="prompt"></param>
        /// <returns>v 6.1, niji 6, niji 7, niji 8, v 7, v 8.2</returns>
        public string GetVersion(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return $"v {MjParseResult.DEFALUT_MJ_VERSION}";
            }

            var result = MjPromptParser.Parse(prompt);
            if (BotType == EBotType.NIJI_JOURNEY || result.IsNijiMode)
            {
                var v = result.GetVersion();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return "niji " + v;
                }
                return $"niji {MjParseResult.DEFALUT_NIJI_VERSION}";
            }
            else
            {
                var v = result.GetVersion();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return "v " + v;
                }
                return $"v {MjParseResult.DEFALUT_MJ_VERSION}";
            }
        }

        /// <summary>
        /// 计算最大公约数（GCD）
        /// </summary>
        /// <param name="value1"></param>
        /// <param name="value2"></param>
        /// <returns></returns>
        public int GCD(int value1, int value2)
        {
            while (value2 != 0)
            {
                var temp = value2;
                value2 = value1 % value2;
                value1 = temp;
            }
            return value1;
        }

        /// <summary>
        /// 转为合作商自定义链接
        /// </summary>
        public void TransformToPartnerUrl()
        {
            var setting = GlobalConfiguration.Setting;
            if (IsPartner && !string.IsNullOrWhiteSpace(setting.LocalStorage?.PartnerCdn))
            {
                // 替换合作商域名
                TransformToPartnerUrl(setting.LocalStorage?.PartnerCdn);
            }
        }

        /// <summary>
        /// 转为合作商自定义链接
        /// </summary>
        public void TransformToPartnerUrl(string partnerCdn)
        {
            if (!IsPartner || string.IsNullOrWhiteSpace(partnerCdn))
            {
                return;
            }

            // 替换合作商域名
            if (!string.IsNullOrWhiteSpace(VideoGenOriginImageUrl)
                && (VideoGenOriginImageUrl.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                || VideoGenOriginImageUrl.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)
                ))
            {
                var uri = new Uri(VideoGenOriginImageUrl);
                VideoGenOriginImageUrl = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            }

            if (VideoUrls?.Count > 0)
            {
                foreach (var item in VideoUrls)
                {
                    if (!string.IsNullOrWhiteSpace(item.Url)
                        && (item.Url.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                        || item.Url.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
                    {
                        var uri = new Uri(item.Url);
                        item.Url = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(ImageUrl)
                && (ImageUrl.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase) 
                || ImageUrl.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
            {
                var uri = new Uri(ImageUrl);
                ImageUrl = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            }

            if (!string.IsNullOrWhiteSpace(Url) 
                && (Url.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                || Url.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
            {
                var uri = new Uri(Url);
                Url = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            }

            if (ImageUrls?.Count > 0)
            {
                foreach (var item in ImageUrls)
                {
                    if (!string.IsNullOrWhiteSpace(item.Url)
                        && (item.Url.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase) 
                        || item.Url.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
                    {
                        var uri = new Uri(item.Url);
                        item.Url = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
                    }

                    if (!string.IsNullOrWhiteSpace(item.Thumbnail) 
                        && (item.Thumbnail.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                        || item.Thumbnail.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
                    {
                        var uri = new Uri(item.Thumbnail);
                        item.Thumbnail = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
                    }
                    else
                    {
                        // 清除缩略图
                        item.Thumbnail = null;
                    }
                }
            }

            // 不应该转换原始内容中的链接
            //if (PartnerTaskInfo?.ImgUrls?.Count > 0)
            //{
            //    foreach (var item in PartnerTaskInfo.ImgUrls)
            //    {
            //        if (!string.IsNullOrWhiteSpace(item.Url) && item.Url.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase))
            //        {
            //            var uri = new Uri(item.Url);
            //            item.Url = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            //        }

            //        if (!string.IsNullOrWhiteSpace(item.Webp) && item.Webp.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase))
            //        {
            //            var uri = new Uri(item.Webp);
            //            item.Webp = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            //        }

            //        if (!string.IsNullOrWhiteSpace(item.Thumbnail) && item.Thumbnail.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase))
            //        {
            //            var uri = new Uri(item.Thumbnail);
            //            item.Thumbnail = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            //        }
            //    }

            //    if (!string.IsNullOrWhiteSpace(PartnerTaskInfo.VideoGenOriginImageUrl))
            //    {
            //        var uri = new Uri(PartnerTaskInfo.VideoGenOriginImageUrl);
            //        PartnerTaskInfo.VideoGenOriginImageUrl = $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
            //    }
            //}
        }

        /// <summary>
        /// 转换 URL 为官方链接或合作商链接。
        /// </summary>
        /// <param name="sourceUrl"></param>
        /// <param name="newUrl"></param>
        /// <returns></returns>
        public string TransformUrl(string sourceUrl, string newUrl = null)
        {
            // 悠船
            if (IsPartner)
            {
                if (!string.IsNullOrWhiteSpace(sourceUrl))
                {
                    var setting = GlobalConfiguration.Setting;
                    if (!string.IsNullOrWhiteSpace(setting.LocalStorage?.PartnerCdn)
                        && (sourceUrl.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                        || sourceUrl.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase)))
                    {
                        var uri = new Uri(sourceUrl);
                        return $"{setting.LocalStorage.PartnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
                    }

                    if (StorageOption == EStorageOption.Partner)
                    {
                        return sourceUrl;
                    }
                    else if (StorageOption == EStorageOption.Official)
                    {
                        // 转为官方链接
                        var uri = new Uri(sourceUrl);

                        // https://youchuan-imagine.oss-cn-shanghai.aliyuncs.com/16e48f88-e900-4fe3-a9f3-4454e44bf19c_0_2.png
                        // https://cdn.midjourney.com/16e48f88-e900-4fe3-a9f3-4454e44bf19c/0_1.png

                        // 如果路径符合 /{guid}_{i}_{n}.png 的结尾，使用正则名称提取
                        var match = Regex.Match(uri.PathAndQuery, @"^/(?<guid>[a-z0-9\-]+)_(?<i>\d+)_(?<n>\d+)\.png$", RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            var guid = match.Groups["guid"].Value;
                            var i = match.Groups["i"].Value;
                            var n = match.Groups["n"].Value;

                            // 返回官方链接
                            return $"https://{MIDJOURNEY_CDN}/{guid}/{i}_{n}.png";
                        }

                        // https://youchuan-imagine.oss-cn-shanghai.aliyuncs.com/e39614f4-a83f-4d39-8402-d807f3a3ca7d_0.mp4
                        // https://cdn.midjourney.com/video/8809c019-f50d-4502-9436-a2716275d546/0.mp4

                        // 如果路径符合 /{guid}_{i}.mp4 的结尾，使用正则名称提取
                        match = Regex.Match(uri.PathAndQuery, @"^/(?<guid>[a-z0-9\-]+)_(?<i>\d+)\.mp4$", RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            var guid = match.Groups["guid"].Value;
                            var i = match.Groups["i"].Value;

                            // 返回官方链接
                            return $"https://{MIDJOURNEY_CDN}/video/{guid}/{i}.mp4";
                        }

                        return $"https://{MIDJOURNEY_CDN}/{uri.PathAndQuery.TrimStart('/')}";
                    }
                }
            }
            // 官方
            else if (IsOfficial)
            {
                if (!string.IsNullOrWhiteSpace(sourceUrl))
                {
                    if (StorageOption == EStorageOption.Official || StorageOption == EStorageOption.Partner)
                    {
                        return sourceUrl;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(newUrl))
                return sourceUrl;

            return newUrl;
        }

        /// <summary>
        /// 转换 URL 为官方链接或合作商链接。
        /// </summary>
        /// <param name="sourceUrl"></param>
        /// <param name="newUrl"></param>
        /// <returns></returns>
        public string TransformToPartnerUrl(string sourceUrl, string partnerCdn)
        {
            // 悠船
            if (IsPartner)
            {
                if (!string.IsNullOrWhiteSpace(sourceUrl) && !string.IsNullOrWhiteSpace(partnerCdn))
                {
                    if (sourceUrl.Contains(YOUCHUAN_CDN_PREFIX, StringComparison.OrdinalIgnoreCase)
                        || sourceUrl.Contains(YOUCHUAN_CDN2, StringComparison.OrdinalIgnoreCase))
                    {
                        var uri = new Uri(sourceUrl);
                        return $"{partnerCdn}/{uri.PathAndQuery.TrimStart('/')}";
                    }
                }
            }
            return sourceUrl;
        }
    }

    /// <summary>
    /// 每个视频对象对应的操作按钮
    /// </summary>
    public class TaskInfoVideoUrl
    {
        public TaskInfoVideoUrl()
        {
        }

        public TaskInfoVideoUrl(string url)
        {
            Url = url;
        }

        /// <summary>
        /// 视频 URL
        /// </summary>
        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// 缩略图 URL
        /// </summary>
        [JsonPropertyName("thumbnail")]
        public string Thumbnail { get; set; }
    }

    /// <summary>
    /// 图像URL信息
    /// </summary>
    public class TaskInfoImageUrl
    {
        public TaskInfoImageUrl()
        {
        }

        public TaskInfoImageUrl(string url, string thumbnail)
        {
            Url = url;
            Thumbnail = thumbnail;
        }

        /// <summary>
        /// 图像 URL
        /// </summary>
        [JsonPropertyName("url")]
        public string Url { get; set; }

        /// <summary>
        /// 缩略图 URL
        /// </summary>
        [JsonPropertyName("thumbnail")]
        public string Thumbnail { get; set; }
    }
}