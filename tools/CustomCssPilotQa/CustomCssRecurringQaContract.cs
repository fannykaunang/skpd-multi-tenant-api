namespace CustomCssPilotQa;

public sealed record CustomCssRecurringQaContract(
    int SkpdId,
    int SettingId,
    string Domain,
    int BaselineVersion,
    string? BaselineHash)
{
    public int PublishVersion => checked(BaselineVersion + 1);
    public int SecondPublishVersion => checked(BaselineVersion + 2);

    public void EnsureDedicatedFixture(string expectedDomain)
    {
        if (!Domain.Equals(expectedDomain, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("qa_fixture_domain_mismatch");
        if (SkpdId <= 0 || SettingId <= 0 || BaselineVersion < 0)
            throw new InvalidOperationException("qa_fixture_invalid");
    }
}
