namespace AiTerra
{
	// 环境变量:新名 AITERRA_<名> 优先,没设再看改名前的 TERRABLIND_<名>(联机/测试脚本里还是旧名)
	public static class EnvVar
	{
		public static string Get(string name)
		{
			string v = System.Environment.GetEnvironmentVariable("AITERRA_" + name);
			return string.IsNullOrWhiteSpace(v) ? System.Environment.GetEnvironmentVariable("TERRABLIND_" + name) : v;
		}
	}
}
