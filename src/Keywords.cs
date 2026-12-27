using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shengyi;

// 0.18.0 · key terms shown on the bottom of a text card. Pure local rules plus a compact
// high-frequency dictionary: no NuGet package, no model, no network. Clipboard content never
// leaves the machine, and this file has no WPF dependency so the console self-test can compile it.
//
// The goal is a quick "what is this clip about" summary, not linguistic segmentation accuracy.
// Entities (URLs, emails, long numbers) are masked first so they neither leak as fragments nor
// dominate the chips; unknown Chinese runs fall back to low-weight 2-grams.
static class Keywords
{
    public const int MaxChars = 4000; // smaller than the 20000 search-index cap: chips need only the head
    public const int MaxCount = 5;
    const int MaxWordLen = 6;

    const string DictionaryText = @"
会议 纪要 周报 月报 日报 季度 年度 计划 安排 通知 公告 需求 方案 设计 开发 测试 上线 发布 验收 评审 复盘 总结 汇报 进度 风险 问题 结论 目标 指标 预算 成本 客户 项目 团队 部门 流程 制度 合同 报价 采购 审批 邮件 附件 链接 资料 文档 表格 文件 文件夹 截图 图片 代码 接口 数据库 服务器 部署 配置 环境 版本 修复 优化 性能 架构 日志 错误 异常 数据 统计 分析 报告 调研 市场 产品 运营 推广 活动 用户 订单 支付 退款 物流 快递 发票 地址 电话 手机 邮箱 姓名 身份证 银行卡 金额 价格 数量 时间 日期 地点
确定 确认 完成 修改 增加 删除 更新 处理 解决 联系 回复 转发 保存 打开 关闭 查看 下载 上传 复制 粘贴 安装 运行 启动 停止 重要 紧急 注意 建议 说明 备注 详情 内容 标题 正文 编号 状态 结果 原因 影响 范围 要求 标准 规范 格式 类型 名称 列表 顺序 方式 方法 步骤 条件 限制 上限 默认 开启 禁用 启用 屏蔽 允许 禁止
今天 明天 昨天 上午 下午 晚上 周末 下周 本月 下月 天气 温度 餐厅 菜单 路线 地铁 高铁 航班 酒店 预约 挂号 体检 药品 处方 收货 付款 转账 余额 密码 账号 验证码 登录 注册 权限 认证 授权 密钥 令牌
工作 办公 任务 待办 清单 协同 分工 负责 跟进 截止 交付 里程碑 排期 延期 变更 补充 调整 核对 检查 抽查 验证 回归 灰度 回滚 备份 恢复 迁移 扩容 监控 告警 故障 排查 定位 根因 现场 值班 交接 培训 分享 学习 阅读 笔记 书签 收藏 参考 来源 出处 引用
公司 企业 单位 机构 学校 学院 课程 考试 成绩 论文 课题 研究 实验 样本 问卷 访谈 简历 面试 入职 离职 薪资 福利 绩效 考核 晋升 岗位 职位 招聘 候选人  Offer
会议纪要 周会 周会纪要 季度发布 发布计划 待办事项 项目管理 产品设计 技术方案 需求分析 测试用例 上线计划 发布说明 版本记录 验收标准 风险评估 复盘总结 周工作计划 月度总结 季度目标 年度规划 预算审批 合同条款 客户反馈 用户调研 竞品分析 市场推广 运营数据 财务报表 发票信息 收货地址 快递单号 联系方式 账号密码 登录凭证 环境变量 配置文件 部署方案 数据库脚本 接口文档 错误日志 性能瓶颈 优化建议 修复方案 回滚方案 备份策略 清理策略 归档策略 搜索功能 分词结果 核心词
前端 后端 全栈 客户端 服务端 小程序 桌面端 移动端 网页 浏览器 插件 扩展 组件 模块 框架 库 依赖 编译 构建 打包 发布 源码 仓库 分支 提交 合并 标签 拉取 推送 部署 灰度 容器 镜像 域名 证书 缓存 队列 异步 并发 线程 内存 磁盘 网络 带宽 延迟 吞吐 索引 查询 排序 筛选 检索 召回 精度 覆盖率
文字 文本 链接 网址 代码 颜色 色值 图片 照片 截图 文件 便签 笔记 标签 智能标签 剪贴板 历史 上限 条数 主题 配色 外观 样式 夹子 晾衣绳 设置 开关 默认值
中国 北京 上海 广州 深圳 杭州 南京 成都 武汉 西安 苏州 天津 重庆 长沙 郑州 青岛 厦门 香港 台湾 澳门 广东 江苏 浙江 山东 四川 湖北 福建 湖南 河南
人民币 美元 欧元 港币 万元 千元 元 块 折 优惠 折扣 满减 运费 税费 合计 总计 小计 单价 总价 数量 规格 型号 颜色 尺寸 重量 材质 品牌 产地 保质期 有效期
第一 第二 第三 第四 第五 首先 其次 最后 另外 同时 此外 因此 所以 但是 然而 如果 假如 除非 无论 即使 虽然 尽管 因为 由于 关于 对于 按照 根据 依据 通过 经过 以及 或者 并且 而且 不仅 还是
可 能 会 要 需 应 该 必须 禁止 不得 无须 无需 暂缓 暂停 继续 完成 进行 开始 结束 取消 撤回 撤销 重试 重新 立即 稍后 提前 延后 定期 每天 每周 每月 每年
";

    const string StopText = @"
的 了 和 是 在 有 我 你 他 她 它 们 这 那 个 把 被 给 从 到 与 及 或 但 而 也 都 就 又 还 很 更 最 太 已 将 正 着 过 吗 呢 吧 啊 呀 哦 嗯 不 没 无 非 请 为 对 中 上 下 里 外 前 后 左 右 内 边 旁 用 以 由 使 让 给 向 往 于 之 其 此 该 各 每 某 何 谁 什么 怎么 如何 为什么 是否 可以 能够 需要 应该 必须 进行 通过 使用 以及 因为 所以 但是 如果 然后 还有 一个 一些 一点 一下 这种 那种 这个 那个 这些 那些 自己 我们 你们 他们 它们 大家 这里 那里 现在 当时 已经 正在 可能 也许 大概 几乎 完全 非常 比较 稍微 特别 主要 基本 简单 具体 相关 有关 如下 以上 以下 附件 如下 内容 的话 时候 之后 之前 期间 里面 上面 下面
the and for with this that from you are was were will have has had not but can may must shall should could would about into over under after before then than also only very just more most some such what when where which who how why all any both each few many much other our their your its been being does did done
www com cn net org http https html rtf txt png jpg jpeg gif webp exe zip pdf doc docx xls xlsx
";

    static readonly HashSet<string> Dict = BuildSet(DictionaryText);
    static readonly HashSet<string> Stop = BuildSet(StopText);

    // Masked before tokenising: URLs, emails, phone/card-like number runs. Keeping the same
    // length preserves every character offset for position scoring and overlap suppression.
    static readonly Regex ProtectedRx = new(
        @"https?://[^\s]+|www\.[^\s]+|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|(?<![0-9A-Za-z])[0-9][0-9\s-]{6,}(?![0-9A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CjkRx = new(@"[\u3400-\u9fff]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex LatinRx = new(@"[A-Za-z][A-Za-z0-9_+#.\-]*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex VersionRx = new(@"(?<![0-9A-Za-z])(?:v)?[0-9]+(?:\.[0-9]+){1,3}(?![0-9A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    sealed class Candidate
    {
        public string Word = "";
        public int Start, End;
        public double Score;
        public bool Fallback;
    }

    static HashSet<string> BuildSet(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) set.Add(w);
        return set;
    }

    public static List<string> Extract(string? text, int max = 3)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text) || max <= 0) return result;
        string src = text.Length > MaxChars ? text[..MaxChars] : text;
        string masked = ProtectedRx.Replace(src, m => new string(' ', m.Length));
        var candidates = new List<Candidate>();
        var frequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Add(string raw, int start, double baseScore, bool fallback)
        {
            string word = raw.Trim(' ', '\t', '.', '-', '_', '#', '+');
            if (word.Length < 2 || word.Length > 32 || Stop.Contains(word)) return;
            if (IsHexColor(word)) return;
            frequency[word] = frequency.TryGetValue(word, out int n) ? n + 1 : 1;
            candidates.Add(new Candidate
            {
                Word = word, Start = start, End = start + raw.Length,
                Score = baseScore, Fallback = fallback,
            });
        }

        foreach (Match m in CjkRx.Matches(masked)) ScanCjk(m.Value, m.Index, Add);
        foreach (Match m in LatinRx.Matches(masked)) Add(m.Value, m.Index, 10, false);
        foreach (Match m in VersionRx.Matches(masked)) Add(m.Value, m.Index, 9, false);

        foreach (var c in candidates)
        {
            int freq = frequency[c.Word];
            double lengthBonus = IsCjk(c.Word)
                ? c.Word.Length <= 3 ? 1.5 : 2.5
                : c.Word.Length is >= 3 and <= 12 ? 2 : 0;
            c.Score += lengthBonus
                + Math.Max(0, 5.0 - c.Start / 60.0)
                + Math.Min(3, freq - 1) * 1.6;
        }

        candidates.Sort((a, b) =>
        {
            int s = b.Score.CompareTo(a.Score);
            if (s != 0) return s;
            s = a.Start.CompareTo(b.Start);
            return s != 0 ? s : string.CompareOrdinal(a.Word, b.Word);
        });

        var chosen = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (chosen.Count >= max) break;
            if (!seen.Add(c.Word)) continue;
            // Suppress overlapping fragments from the n-gram fallback, and prefer the longer
            // dictionary word when both cover the same span.
            if (chosen.Any(o => c.Start < o.End && o.Start < c.End)) continue;
            chosen.Add(c);
        }
        return chosen.Select(c => c.Word).ToList();
    }

    static void ScanCjk(string run, int offset, Action<string, int, double, bool> add)
    {
        int i = 0;
        while (i < run.Length)
        {
            int len = 0;
            for (int n = Math.Min(MaxWordLen, run.Length - i); n >= 2; n--)
            {
                if (!Dict.Contains(run.Substring(i, n))) continue;
                len = n;
                break;
            }
            if (len > 0)
            {
                add(run.Substring(i, len), offset + i, 12, false);
                i += len;
            }
            else
            {
                // Unknown word: emit a cheap 2-gram and advance one character so a later
                // dictionary hit starting inside this run is still found.
                if (i + 2 <= run.Length) add(run.Substring(i, 2), offset + i, 3.5, true);
                i++;
            }
        }
    }

    static bool IsCjk(string s)
    {
        foreach (char c in s) if (c is >= '\u3400' and <= '\u9fff') return true;
        return false;
    }

    static bool IsHexColor(string s)
    {
        if (s.Length != 6 && s.Length != 8) return false;
        int digits = 0, letters = 0;
        foreach (char c in s)
        {
            if (c is >= '0' and <= '9') digits++;
            else if (c is >= 'a' and <= 'f' or >= 'A' and <= 'F') letters++;
            else return false;
        }
        return digits > 0 && letters > 0;
    }
}
