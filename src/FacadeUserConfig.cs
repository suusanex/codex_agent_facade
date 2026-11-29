/// <summary>
/// ユーザー領域の Facade 設定。publish 成果物とは別パスに置く。
/// </summary>
public static class FacadeUserConfig
{
    public const string FileName = "config.json";

    public static string GetDefaultPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "." + AgentRunLogFactory.DefaultProductDirectoryName,
            FileName);
    }
}
