namespace BarakoCMS.Kubernetes;

public class ClusterStatus
{
    public bool IsInCluster { get; set; }
    public bool IsConnected { get; set; }
    public string ConnectionMethod { get; set; } = "None";
    public List<NodeInfo> Nodes { get; set; } = new();
    public List<DeploymentInfo> Deployments { get; set; } = new();
    public string Error { get; set; } = string.Empty;
}

public class NodeInfo
{
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}

public class DeploymentInfo
{
    public string Name { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    public int Replicas { get; set; }
    public int Available { get; set; }
}
