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
namespace Midjourney.Base
{
    /// <summary>
    /// 逻辑异常
    /// </summary>
    public class LogicException : Exception
    {
        public LogicException()
        { }

        public LogicException(string message)
            : base(message)
        { }

        public LogicException(string message, Exception innerException)
            : base(message, innerException)
        { }

        public LogicException(int code, string message)
           : base(message)
        {
            Code = code;
        }

        /// <summary>
        /// 自定义错误编码
        /// </summary>
        public int Code { get; private set; }
    }

    /// <summary>
    /// 参数异常
    /// </summary>
    public class LogicParamException : LogicException
    {
        public LogicParamException(string message = "参数异常")
           : base(message)
        {

        }
    }

    /// <summary>
    /// 悠船账号因当日 relax 异常使用被上游拒绝时抛出的业务异常。
    /// 上层可据此在开启悠船自动重试时切换其他悠船账号重试，而不是直接判定任务失败。
    /// </summary>
    public class YouChuanRelaxAbnormalException : Exception
    {
        /// <summary>
        /// 上游返回的 relax 异常使用拒绝原因。
        /// </summary>
        public string Reason { get; }

        /// <summary>
        /// 初始化悠船 relax 异常使用被拒绝异常。
        /// </summary>
        /// <param name="reason">上游返回的拒绝原因（用于日志与重试记录，可能为空）。</param>
        public YouChuanRelaxAbnormalException(string reason)
            : base(reason)
        {
            Reason = reason;
        }
    }
}
