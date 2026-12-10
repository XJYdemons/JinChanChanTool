using JinChanChanTool.DataClass;
using JinChanChanTool.Services.Localization;

namespace JinChanChanTool.Services.DataServices
{
    /// <summary>
    /// 网络更新数据的数据质量闸门。
    /// 存在的问题：统计接口或详情接口部分失败时，旧实现仍会把残缺结果整表覆盖写盘，
    /// 用户拿到的数据比更新前更差（全员默认评级、部分英雄推荐装备凭空消失），
    /// 而且写入会刷新更新时间，导致接下来一整个更新周期内都不再重试。
    /// 这里在写盘前做一次完整度校验：不达标就放弃本次写入，保留旧数据并让下次继续重试。
    /// </summary>
    public static class UpdateDataValidator
    {
        /// <summary>阵容数据可接受的最低条数。</summary>
        private const int MinimumLineupCount = 5;

        /// <summary>阵容数据相对旧数据的保留比例下限。</summary>
        private const double MinimumLineupRetentionRatio = 0.6;

        /// <summary>装备数据可接受的最低英雄数。</summary>
        private const int MinimumEquipmentCount = 5;

        /// <summary>装备数据相对旧数据的保留比例下限。</summary>
        private const double MinimumEquipmentRetentionRatio = 0.7;

        /// <summary>
        /// 校验爬取到的阵容数据是否可以写入。
        /// 判定标准：至少要有一定数量“算出了统计评级且包含英雄”的阵容，
        /// 并且相对旧数据不能缩减太多。
        /// </summary>
        /// <param name="crawledLineUps">本次爬取到的阵容</param>
        /// <param name="existingLineUpCount">当前已保存的阵容条数</param>
        /// <param name="reason">不通过时的原因描述</param>
        /// <returns>是否允许写入</returns>
        public static bool IsLineupUpdateAcceptable(
            IReadOnlyList<RecommendedLineUp>? crawledLineUps,
            int existingLineUpCount,
            out string reason)
        {
            reason = string.Empty;

            if (crawledLineUps == null || crawledLineUps.Count == 0)
            {
                reason = LocalizationProvider.Get("RecommendUpdate.Reason.NoLineup");
                return false;
            }

            // AverageRank 只有统计接口成功并算出评级后才会大于 0，
            // 用它来判断“这份阵容是不是真的带评级”，而不是看 Tier 的默认值。
            int gradedCount = crawledLineUps.Count(lineUp =>
                lineUp != null &&
                lineUp.AverageRank > 0 &&
                lineUp.LineUpUnits != null &&
                lineUp.LineUpUnits.Count > 0);

            if (gradedCount < MinimumLineupCount)
            {
                reason = LocalizationProvider.Get("RecommendUpdate.Reason.GradedLineupTooFew", gradedCount, MinimumLineupCount);
                return false;
            }

            if (existingLineUpCount > 0)
            {
                int requiredCount = (int)Math.Ceiling(existingLineUpCount * MinimumLineupRetentionRatio);
                if (gradedCount < requiredCount)
                {
                    reason = LocalizationProvider.Get("RecommendUpdate.Reason.GradedLineupDropped", gradedCount, (int)Math.Round(MinimumLineupRetentionRatio * 100), requiredCount);
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 校验爬取到的装备数据是否可以写入。
        /// 判定标准：至少要有一定数量“英雄名与装备列表都完整”的条目，
        /// 并且相对旧数据不能缩减太多。
        /// </summary>
        /// <param name="crawledEquipments">本次爬取到的装备数据</param>
        /// <param name="existingEquipmentCount">当前已保存的英雄数量</param>
        /// <param name="reason">不通过时的原因描述</param>
        /// <returns>是否允许写入</returns>
        public static bool IsEquipmentUpdateAcceptable(
            IReadOnlyList<DataClass.RecommendedEquipment>? crawledEquipments,
            int existingEquipmentCount,
            out string reason)
        {
            reason = string.Empty;

            if (crawledEquipments == null || crawledEquipments.Count == 0)
            {
                reason = LocalizationProvider.Get("RecommendUpdate.Reason.NoEquipment");
                return false;
            }

            int validCount = crawledEquipments.Count(equipment =>
                equipment != null &&
                !string.IsNullOrWhiteSpace(equipment.HeroName) &&
                equipment.Equipments != null &&
                equipment.Equipments.Count > 0 &&
                equipment.Equipments.Any(name => !string.IsNullOrWhiteSpace(name)));

            if (validCount < MinimumEquipmentCount)
            {
                reason = LocalizationProvider.Get("RecommendUpdate.Reason.ValidEquipmentTooFew", validCount, MinimumEquipmentCount);
                return false;
            }

            if (existingEquipmentCount > 0)
            {
                int requiredCount = (int)Math.Ceiling(existingEquipmentCount * MinimumEquipmentRetentionRatio);
                if (validCount < requiredCount)
                {
                    reason = LocalizationProvider.Get("RecommendUpdate.Reason.ValidEquipmentDropped", validCount, (int)Math.Round(MinimumEquipmentRetentionRatio * 100), requiredCount);
                    return false;
                }
            }

            return true;
        }
    }
}
