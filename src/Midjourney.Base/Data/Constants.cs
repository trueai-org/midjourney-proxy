﻿// Midjourney Proxy - Proxy for Midjourney's Discord, enabling AI drawings via API with one-click face swap. A free, non-profit drawing API project.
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

namespace Midjourney.Base.Data
{
    /// <summary>
    /// 常量类.
    /// </summary>
    public static class Constants
    {
        /// <summary>
        /// 默认配置 ID
        /// </summary>
        public const string DEFAULT_SETTING_ID = "default";

        /// <summary>
        /// 超管用户 ID
        /// </summary>
        public const string ADMIN_USER_ID = "admin";

        /// <summary>
        /// 默认普通绘图用户 ID
        /// </summary>
        public const string DEFAULT_USER_ID = "user";

        /// <summary>
        /// 简单的
        /// </summary>
        public const string DEFAULT_DOMAIN_ID = "simple";

        /// <summary>
        /// 完整的
        /// </summary>
        public const string DEFAULT_DOMAIN_FULL_ID = "full";

        /// <summary>
        /// 默认禁用词 ID
        /// </summary>
        public const string DEFAULT_BANNED_WORD_ID = "default";

        /// <summary>
        /// 官方默认违规词  ID
        /// </summary>
        public const string OFFICIAL_DEFAULT_BANNED_WORD_ID = "official_default";

        /// <summary>
        /// 确认违规词库 ID
        /// 违规词测试确认违规后自动追加到该违规词条
        /// </summary>
        public const string CONFIRMED_VIOLATION_BANNED_WORD_ID = "confirmed_violation";

        // -----------------

        /// <summary>
        /// niji journey Bot 应用 ID
        /// </summary>
        public const string NIJI_APPLICATION_ID = "1022952195194359889";

        /// <summary>
        /// Midjourney Bot 应用 ID
        /// </summary>
        public const string MJ_APPLICATION_ID = "936929561302675456";

        // 任务扩展属性 start

        /// <summary>
        /// 通知回调地址.
        /// </summary>
        public const string TASK_PROPERTY_NOTIFY_HOOK = "notifyHook";

        /// <summary>
        /// bot类型，mj(默认)或niji
        /// MID_JOURNEY | NIJI_JOURNEY
        /// </summary>
        public const string TASK_PROPERTY_BOT_TYPE = "botType";

        /// <summary>
        /// 最终提示.
        /// </summary>
        public const string TASK_PROPERTY_FINAL_PROMPT = "finalPrompt";

        /// <summary>
        /// 图生文任务实际成功调用的上游接口次数（用于按实际次数累计每日图生文额度）。
        /// </summary>
        public const string TASK_PROPERTY_DESCRIBE_CALL_COUNT = "describeCallCount";

        /// <summary>
        /// 是否为重制 remix 模式
        /// </summary>
        public const string TASK_PROPERTY_REMIX = "remix";

        /// <summary>
        /// 原始消息内容
        /// </summary>
        public const string TASK_PROPERTY_MESSAGE_CONTENT = "messageContent";

        /// <summary>
        /// 消息ID.
        /// </summary>
        public const string TASK_PROPERTY_MESSAGE_ID = "messageId";

        /// <summary>
        /// 消息哈希.
        /// </summary>
        public const string TASK_PROPERTY_MESSAGE_HASH = "messageHash";

        /// <summary>
        /// 进度消息ID.
        /// </summary>
        public const string TASK_PROPERTY_PROGRESS_MESSAGE_ID = "progressMessageId";

        /// <summary>
        /// 执行动作 custom_id
        /// </summary>
        public const string TASK_PROPERTY_CUSTOM_ID = "custom_id";

        /// <summary>
        /// 标志.
        /// </summary>
        public const string TASK_PROPERTY_FLAGS = "flags";

        /// <summary>
        /// 随机数.
        /// </summary>
        public const string TASK_PROPERTY_NONCE = "nonce";

        /// <summary>
        /// Discord实例ID = Discord频道ID
        /// </summary>
        public const string TASK_PROPERTY_DISCORD_INSTANCE_ID = "discordInstanceId";

        /// <summary>
        /// Discord频道ID = Discord实例ID
        /// </summary>
        public const string TASK_PROPERTY_DISCORD_CHANNEL_ID = "discordChannelId";

        /// <summary>
        /// 引用消息ID.
        /// </summary>
        public const string TASK_PROPERTY_REFERENCED_MESSAGE_ID = "referencedMessageId";

        /// <summary>
        /// 局部重绘弹窗 custom_id
        /// </summary>
        public const string TASK_PROPERTY_IFRAME_MODAL_CREATE_CUSTOM_ID = "iframe_modal_custom_id";

        /// <summary>
        /// remix 模式下的自定义ID
        /// </summary>
        public const string TASK_PROPERTY_REMIX_CUSTOM_ID = "remix_custom_id";

        /// <summary>
        /// remix 模式下的弹窗
        /// </summary>

        public const string TASK_PROPERTY_REMIX_MODAL = "remix_modal";

        /// <summary>
        /// remix 模式下 U 图 custom_id
        /// </summary>
        public const string TASK_PROPERTY_REMIX_U_CUSTOM_ID = "remix_u_custom_id";

        /// <summary>
        /// 执行 action 操作的第几张图片，从 1 开始
        /// </summary>
        public const string TASK_PROPERTY_ACTION_INDEX = "action_index";

        /// <summary>
        /// 异步垫图暂存引用列表（JSON），包含 Key/MimeType/Index/Size
        /// </summary>
        public const string TASK_PROPERTY_IMAGINE_INPUTS = "imagineInputs";

        /// <summary>
        /// 是否需要工作线程准备异步垫图
        /// </summary>
        public const string TASK_PROPERTY_IMAGINE_NEED_PREPARE = "imagineNeedPrepare";

        /// <summary>
        /// 异步垫图是否已经准备完成（上传并写入提示词）
        /// </summary>
        public const string TASK_PROPERTY_IMAGINE_PREPARED = "imaginePrepared";

        /// <summary>
        /// 异步垫图准备完成后的图片链接（JSON）
        /// </summary>
        public const string TASK_PROPERTY_IMAGINE_PREPARED_URLS = "imaginePreparedUrls";

        /// <summary>
        /// 悠船 relax 异常使用自动重试时已尝试过的账号实例 ID 列表（英文逗号分隔）。
        /// 仅存储实际被上游拒绝过的实例 ID，用于换号重试去重和限制最大重试次数。
        /// </summary>
        public const string TASK_PROPERTY_YOUCHUAN_RELAX_RETRY_INSTANCES = "youchuanRelaxRetryInstances";

        // 任务扩展属性 end

        /// <summary>
        /// API密钥请求头名称.
        /// </summary>
        public const string API_SECRET_HEADER_NAME = "mj-api-secret";

        /// <summary>
        /// 默认的Discord用户代理.
        /// </summary>
        public const string DEFAULT_DISCORD_USER_AGENT = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/112.0.0.0 Safari/537.36";

        /// <summary>
        /// MJ消息已处理标志.
        /// </summary>
        public const string MJ_MESSAGE_HANDLED = "mj_proxy_handled";

        /// <summary>
        /// 语言参数，用于指定返回的语言
        /// </summary>
        public const string TASK_PROPERTY_LANGUAGE = "language";

        /// <summary>
        /// 视频扩展的目标任务ID（用于记录需要在哪个任务完成后执行扩展）
        /// </summary>
        public const string TASK_PROPERTY_VIDEO_EXTEND_TARGET_TASK_ID = "video_extend_target_task_id";

        /// <summary>
        /// 视频扩展的原始提示词
        /// </summary>
        public const string TASK_PROPERTY_VIDEO_EXTEND_PROMPT = "video_extend_prompt";

        /// <summary>
        /// 视频扩展的 motion 参数
        /// </summary>
        public const string TASK_PROPERTY_VIDEO_EXTEND_MOTION = "video_extend_motion";

        /// <summary>
        /// 视频扩展的 index 参数
        /// </summary>
        public const string TASK_PROPERTY_VIDEO_EXTEND_INDEX = "video_extend_index";

        /// <summary>
        /// 违规词测试任务 ID（任务扩展属性）
        /// 存在该属性时，该任务属于违规词测试任务，提交时跳过本地违规词检查，
        /// 以便让上游返回真实的审核结果。
        /// </summary>
        public const string TASK_PROPERTY_BANNED_WORD_TEST_ID = "bannedWordTestId";

        // --------------- redis ---------------

        /// <summary>
        /// Redis 通知/订阅频道名称
        /// </summary>
        public const string REDIS_NOTIFY_CHANNEL = "MJ_NOTIFY_CHANNEL";
    }
}