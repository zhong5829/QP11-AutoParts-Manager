using QP11.Core.Entities;
using QP11.Core.Exceptions;

namespace QP11.Tests.Entities;

public class ClientInforTests
{
    // 折扣分档已取消（等级字段从未启用），统一按默认上限 0.95 校验
    [Fact]
    public void ValidateDiscount_WithinLimit_DoesNotThrow()
    {
        var client = new ClientInfor { Level = "虹梅" };
        client.ValidateDiscount(0.95m); // Should not throw
    }

    [Fact]
    public void ValidateDiscount_OverLimit_ThrowsBusinessRuleException()
    {
        var client = new ClientInfor { Level = "月结" };
        Assert.Throws<BusinessRuleException>(() => client.ValidateDiscount(0.96m));
    }

    [Fact]
    public void ValidateDiscount_NullLevel_UsesDefaultLimit()
    {
        var client = new ClientInfor();
        client.ValidateDiscount(0.95m); // Should not throw
        Assert.Throws<BusinessRuleException>(() => client.ValidateDiscount(0.96m));
    }
}
