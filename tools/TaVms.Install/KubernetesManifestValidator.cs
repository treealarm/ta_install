using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaVms.Install;

/// <summary>Checks the rendered Kubernetes resource graph: document shape, DNS names, unique
/// objects, and every reference between objects — Secret/ConfigMap type, namespace, name and data
/// key, PersistentVolumeClaim claims, volume mounts and their subPath keys, Dapr token secrets and
/// app-id Services, Service selectors and target ports, cluster-local DNS Service/port references
/// and NetworkPolicy namespace/pod selectors. Runs at render time without a cluster.</summary>
public static partial class KubernetesManifestValidator
{
  private static readonly HashSet<string> AllowedTopLevelKeys = new(StringComparer.Ordinal)
  {
    "apiVersion", "kind", "metadata", "spec", "type", "data", "stringData",
  };

  private sealed record KubeObject(
    string Source, string Kind, string Namespace, string Name, Dictionary<string, object?> Root)
  {
    public string Display => $"{Kind}/{Name}";
  }

  private sealed record VolumeSpec(string Name, string? Kind, string? Reference);

  private sealed record MountSpec(string Name, string? SubPath);

  private sealed record PodSpec(
    KubeObject Owner,
    Dictionary<string, string> Labels,
    IReadOnlyList<VolumeSpec> Volumes,
    IReadOnlyList<MountSpec> Mounts,
    IReadOnlyDictionary<string, string> Annotations,
    IReadOnlySet<int> ContainerPorts);

  public static IReadOnlyList<string> Validate(IReadOnlyList<RenderedFile> files, InstallationPlan plan)
  {
    var errors = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var objects = new List<KubeObject>();
    foreach (var file in files)
    {
      foreach (var raw in file.Content.ReplaceLineEndings("\n").Split("\n---\n"))
      {
        var doc = raw.Trim('\n');
        if (doc.Length == 0) continue;
        Dictionary<string, object?> root;
        try
        {
          root = ManifestYaml.ParseMapping(doc);
        }
        catch (YamlParseException ex)
        {
          errors.Add($"{file.RelativePath}: {ex.Message}");
          continue;
        }
        var apiVersion = Scalar(root, "apiVersion");
        var kind = Scalar(root, "kind");
        var metadata = Map(root, "metadata");
        var name = metadata is null ? null : Scalar(metadata, "name");
        var ns = metadata is null ? null : Scalar(metadata, "namespace");
        if (apiVersion is null) errors.Add($"{file.RelativePath}: a document has no apiVersion");
        if (kind is null) { errors.Add($"{file.RelativePath}: a document has no kind"); continue; }
        if (name is null) { errors.Add($"{file.RelativePath}: {kind} has no metadata.name"); continue; }
        if (!DnsLabel().IsMatch(name))
          errors.Add($"{file.RelativePath}: {kind} name '{name}' is not a DNS label");
        if (kind != "Namespace" && ns is null)
          errors.Add($"{file.RelativePath}: {kind}/{name} has no namespace");
        if (ns is not null && !DnsLabel().IsMatch(ns))
          errors.Add($"{file.RelativePath}: namespace '{ns}' is not a DNS label");
        var key = $"{kind}/{ns ?? ""}/{name}";
        if (!seen.Add(key)) errors.Add($"{file.RelativePath}: duplicate {key}");
        foreach (var topKey in root.Keys)
        {
          if (!AllowedTopLevelKeys.Contains(topKey))
            errors.Add($"{file.RelativePath}: {kind}/{name} has a top-level key '{topKey}' outside spec");
        }
        objects.Add(new KubeObject(file.RelativePath, kind, ns ?? "", name, root));
      }
    }

    var namespaces = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    foreach (var obj in objects.Where(o => o.Kind == "Namespace"))
      namespaces.TryAdd(obj.Name, ReadLabels(Map(obj.Root, "metadata")));

    var secrets = ObjectsByNamespace(objects.Where(o => o.Kind == "Secret"));
    var configMaps = ObjectsByNamespace(objects.Where(o => o.Kind == "ConfigMap"));
    var pvcs = NamesByNamespace(objects.Where(o => o.Kind == "PersistentVolumeClaim"));
    var services = ObjectsByNamespace(objects.Where(o => o.Kind == "Service"));
    var dataKeys = new Dictionary<KubeObject, HashSet<string>>();
    foreach (var obj in objects.Where(o => o.Kind is "Secret" or "ConfigMap"))
      dataKeys[obj] = ReadDataKeys(obj.Root);

    foreach (var obj in objects.Where(o => o.Kind is "Secret" or "ConfigMap" or
               "PersistentVolumeClaim" or "Service" or "Deployment" or "Component"))
    {
      if (!namespaces.ContainsKey(obj.Namespace))
        errors.Add($"{obj.Display} lives in namespace '{obj.Namespace}' which is not rendered");
    }

    void Require(KubeObject owner, string kind, string? name, string? key)
    {
      if (string.IsNullOrEmpty(name))
      {
        errors.Add($"{owner.Display} in namespace '{owner.Namespace}' has a {kind} reference without a name");
        return;
      }
      var same = kind == "Secret" ? secrets : configMaps;
      var other = kind == "Secret" ? configMaps : secrets;
      if (!same.TryGetValue(owner.Namespace, out var byName) || !byName.TryGetValue(name, out var target))
      {
        if (other.TryGetValue(owner.Namespace, out var otherByName) && otherByName.ContainsKey(name))
          errors.Add($"{owner.Display} references {kind} '{name}' in namespace '{owner.Namespace}', but it is a {(kind == "Secret" ? "ConfigMap" : "Secret")}");
        else
          errors.Add($"{owner.Display} references missing {kind} '{name}' in namespace '{owner.Namespace}'");
        return;
      }
      if (key is not null && !dataKeys[target].Contains(key))
        errors.Add($"{owner.Display} references missing key '{key}' in {kind} '{name}' (namespace '{owner.Namespace}')");
    }

    foreach (var obj in objects.Where(o => o.Kind != "Namespace"))
      WalkReferences(obj, obj.Root, errors, Require, secrets, configMaps, pvcs);

    var podSpecs = objects
      .Where(o => o.Kind is "Deployment" or "StatefulSet" or "DaemonSet")
      .Select(ReadPodSpec)
      .Where(p => p is not null)
      .Select(p => p!)
      .ToList();

    foreach (var pod in podSpecs)
      CheckPodSpec(pod, errors, dataKeys, secrets, configMaps, services);

    foreach (var service in objects.Where(o => o.Kind == "Service"))
      CheckService(service, podSpecs, errors);

    foreach (var policy in objects.Where(o => o.Kind == "NetworkPolicy"))
      CheckNetworkPolicy(policy, namespaces, podSpecs, errors);

    CheckDnsReferences(objects, namespaces, services, errors);

    foreach (var ns in namespaces.Keys)
    {
      if (!objects.Any(o => o.Namespace == ns && o.Kind == "NetworkPolicy" && o.Name == "default-deny"))
        errors.Add($"namespace '{ns}' has no default-deny NetworkPolicy");
    }
    foreach (var instance in plan.Instances)
    {
      var ns = KubernetesRenderer.InstanceNamespace(plan, instance);
      foreach (var kind in new[] { "Namespace", "Secret", "Service", "NetworkPolicy" })
      {
        if (!objects.Any(o => o.Kind == kind && (kind == "Namespace" ? o.Name == ns : o.Namespace == ns)))
          errors.Add($"instance {instance.Key}: namespace '{ns}' renders no {kind}");
      }
      if (!objects.Any(o => o.Namespace == ns && o.Kind == "PersistentVolumeClaim"))
        errors.Add($"instance {instance.Key}: namespace '{ns}' renders no PersistentVolumeClaim");
      var mediaMtxObjects = objects.Where(o => o.Namespace == ns &&
        o.Name.StartsWith($"mediamtx-{instance.Slot}", StringComparison.Ordinal)).ToList();
      if (instance.MediaMtx && mediaMtxObjects.Count == 0)
        errors.Add($"instance {instance.Key}: mediaMtx is enabled but no MediaMTX manifest was rendered");
      if (!instance.MediaMtx && mediaMtxObjects.Count > 0)
        errors.Add($"instance {instance.Key}: mediaMtx is disabled but MediaMTX manifests were rendered");
    }

    if (errors.Count > 0)
      throw new ManifestException("kubernetes manifest validation failed:\n  " + string.Join("\n  ", errors));
    return errors;
  }

  private static void WalkReferences(
    KubeObject owner, object? node, List<string> errors, Action<KubeObject, string, string?, string?> require,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> secrets,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> configMaps,
    IReadOnlyDictionary<string, HashSet<string>> pvcs)
  {
    if (node is Dictionary<string, object?> map)
    {
      if (map.TryGetValue("secretKeyRef", out var secretKeyRef) && secretKeyRef is Dictionary<string, object?> secretKeyMap)
        require(owner, "Secret", Scalar(secretKeyMap, "name"), Scalar(secretKeyMap, "key"));
      if (map.TryGetValue("configMapKeyRef", out var configMapKeyRef) && configMapKeyRef is Dictionary<string, object?> configMapKeyMap)
        require(owner, "ConfigMap", Scalar(configMapKeyMap, "name"), Scalar(configMapKeyMap, "key"));
      if (map.TryGetValue("secretRef", out var secretRef) && secretRef is Dictionary<string, object?> secretRefMap)
        require(owner, "Secret", Scalar(secretRefMap, "name"), null);
      if (map.TryGetValue("configMapRef", out var configMapRef) && configMapRef is Dictionary<string, object?> configMapRefMap)
        require(owner, "ConfigMap", Scalar(configMapRefMap, "name"), null);
      if (map.TryGetValue("secret", out var secret) && secret is Dictionary<string, object?> secretMap &&
          secretMap.ContainsKey("secretName"))
      {
        var name = Scalar(secretMap, "secretName");
        require(owner, "Secret", name, null);
        CheckVolumeItemKeys(owner, "Secret", name, secretMap, errors, secrets, configMaps);
      }
      if (map.TryGetValue("configMap", out var configMap) && configMap is Dictionary<string, object?> configMapMap &&
          configMapMap.ContainsKey("name"))
      {
        var name = Scalar(configMapMap, "name");
        require(owner, "ConfigMap", name, null);
        CheckVolumeItemKeys(owner, "ConfigMap", name, configMapMap, errors, secrets, configMaps);
      }
      if (map.TryGetValue("persistentVolumeClaim", out var pvc) && pvc is Dictionary<string, object?> pvcMap)
      {
        var claim = Scalar(pvcMap, "claimName");
        if (string.IsNullOrEmpty(claim))
          errors.Add($"{owner.Display} has a PersistentVolumeClaim volume without claimName");
        else if (!pvcs.TryGetValue(owner.Namespace, out var claims) || !claims.Contains(claim))
          errors.Add($"{owner.Display} references missing PersistentVolumeClaim '{claim}' in namespace '{owner.Namespace}'");
      }
      foreach (var value in map.Values) WalkReferences(owner, value, errors, require, secrets, configMaps, pvcs);
    }
    else if (node is List<object?> list)
    {
      foreach (var item in list) WalkReferences(owner, item, errors, require, secrets, configMaps, pvcs);
    }
  }

  private static void CheckVolumeItemKeys(
    KubeObject owner, string kind, string? reference, Dictionary<string, object?> source,
    List<string> errors,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> secrets,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> configMaps)
  {
    if (string.IsNullOrEmpty(reference) || List(source, "items") is not { } items) return;
    var index = kind == "Secret" ? secrets : configMaps;
    if (!index.TryGetValue(owner.Namespace, out var byName) || !byName.TryGetValue(reference, out var target)) return;
    var keys = ReadDataKeys(target.Root);
    foreach (var item in items.OfType<Dictionary<string, object?>>())
    {
      var key = Scalar(item, "key");
      if (!string.IsNullOrEmpty(key) && !keys.Contains(key))
        errors.Add($"{owner.Display} volume item references missing key '{key}' in {kind} '{reference}' (namespace '{owner.Namespace}')");
    }
  }

  private static PodSpec? ReadPodSpec(KubeObject obj)
  {
    var spec = Map(obj.Root, "spec");
    var template = spec is null ? null : Map(spec, "template");
    var templateMeta = template is null ? null : Map(template, "metadata");
    var pod = template is null ? null : Map(template, "spec");
    if (templateMeta is null || pod is null) return null;
    var labels = ReadLabels(templateMeta);
    var annotations = ReadStringMap(Map(templateMeta, "annotations"));
    var volumes = new List<VolumeSpec>();
    if (List(pod, "volumes") is { } volumeList)
    {
      foreach (var raw in volumeList.OfType<Dictionary<string, object?>>())
      {
        var name = Scalar(raw, "name");
        if (string.IsNullOrEmpty(name)) continue;
        if (raw.TryGetValue("persistentVolumeClaim", out var pvc) && pvc is Dictionary<string, object?> pvcMap)
          volumes.Add(new VolumeSpec(name, "PersistentVolumeClaim", Scalar(pvcMap, "claimName")));
        else if (raw.TryGetValue("secret", out var secret) && secret is Dictionary<string, object?> secretMap)
          volumes.Add(new VolumeSpec(name, "Secret", Scalar(secretMap, "secretName")));
        else if (raw.TryGetValue("configMap", out var configMap) && configMap is Dictionary<string, object?> configMapMap)
          volumes.Add(new VolumeSpec(name, "ConfigMap", Scalar(configMapMap, "name")));
        else
          volumes.Add(new VolumeSpec(name, null, null));
      }
    }
    var mounts = new List<MountSpec>();
    var ports = new HashSet<int>();
    if (List(pod, "containers") is { } containers)
    {
      foreach (var container in containers.OfType<Dictionary<string, object?>>())
      {
        if (List(container, "volumeMounts") is { } volumeMounts)
        {
          foreach (var raw in volumeMounts.OfType<Dictionary<string, object?>>())
          {
            var name = Scalar(raw, "name");
            if (!string.IsNullOrEmpty(name))
              mounts.Add(new MountSpec(name, Scalar(raw, "subPath")));
          }
        }
        if (List(container, "ports") is { } containerPorts)
        {
          foreach (var raw in containerPorts.OfType<Dictionary<string, object?>>())
          {
            if (int.TryParse(Scalar(raw, "containerPort"), out var port)) ports.Add(port);
          }
        }
      }
    }
    return new PodSpec(obj, labels, volumes, mounts, annotations, ports);
  }

  private static void CheckPodSpec(
    PodSpec pod, List<string> errors, IReadOnlyDictionary<KubeObject, HashSet<string>> dataKeys,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> secrets,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> configMaps,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> services)
  {
    var volumesByName = new Dictionary<string, VolumeSpec>(StringComparer.Ordinal);
    foreach (var volume in pod.Volumes)
    {
      if (!volumesByName.TryAdd(volume.Name, volume))
        errors.Add($"{pod.Owner.Display} declares volume '{volume.Name}' more than once");
    }
    foreach (var mount in pod.Mounts)
    {
      if (!volumesByName.TryGetValue(mount.Name, out var volume))
      {
        errors.Add($"{pod.Owner.Display} volumeMount '{mount.Name}' references a volume that is not declared in volumes");
        continue;
      }
      if (string.IsNullOrEmpty(mount.SubPath) || volume.Kind is not ("Secret" or "ConfigMap")) continue;
      var index = volume.Kind == "Secret" ? secrets : configMaps;
      if (string.IsNullOrEmpty(volume.Reference) ||
          !index.TryGetValue(pod.Owner.Namespace, out var byName) ||
          !byName.TryGetValue(volume.Reference, out var target)) continue;
      if (!dataKeys[target].Contains(mount.SubPath))
        errors.Add($"{pod.Owner.Display} volumeMount '{mount.Name}' uses subPath '{mount.SubPath}', which is not a key of {volume.Kind} '{volume.Reference}' in namespace '{pod.Owner.Namespace}'");
    }

    var spec = Map(pod.Owner.Root, "spec");
    var selector = spec is null ? null : Map(spec, "selector");
    var matchLabels = ReadStringMap(selector is null ? null : Map(selector, "matchLabels"));
    foreach (var (key, value) in matchLabels)
    {
      if (!pod.Labels.TryGetValue(key, out var podValue) || podValue != value)
        errors.Add($"{pod.Owner.Display} selector does not match the pod template labels");
    }

    if (pod.Annotations.TryGetValue("dapr.io/api-token-secret", out var apiTokenSecret))
      RequireSecretKey(pod.Owner, apiTokenSecret, errors, secrets, dataKeys);
    if (pod.Annotations.TryGetValue("dapr.io/app-token-secret", out var appTokenSecret))
      RequireSecretKey(pod.Owner, appTokenSecret, errors, secrets, dataKeys);
    if (pod.Annotations.TryGetValue("dapr.io/app-id", out var appId) && !string.IsNullOrEmpty(appId))
    {
      if (!services.TryGetValue(pod.Owner.Namespace, out var byName) || !byName.ContainsKey(appId))
        errors.Add($"{pod.Owner.Display} references missing Service '{appId}' for dapr.io/app-id in namespace '{pod.Owner.Namespace}'");
    }

    void RequireSecretKey(
      KubeObject owner, string secretName, List<string> errorList,
      IReadOnlyDictionary<string, Dictionary<string, KubeObject>> secretIndex,
      IReadOnlyDictionary<KubeObject, HashSet<string>> keys)
    {
      if (string.IsNullOrEmpty(secretName))
      {
        errorList.Add($"{owner.Display} has an empty dapr.io token secret annotation");
        return;
      }
      if (!secretIndex.TryGetValue(owner.Namespace, out var byName) || !byName.TryGetValue(secretName, out var target))
      {
        errorList.Add($"{owner.Display} references missing Secret '{secretName}' in namespace '{owner.Namespace}'");
        return;
      }
      if (!keys[target].Contains("token"))
        errorList.Add($"{owner.Display} references missing key 'token' in Secret '{secretName}' (namespace '{owner.Namespace}')");
    }
  }

  private static void CheckService(KubeObject service, IReadOnlyList<PodSpec> podSpecs, List<string> errors)
  {
    var spec = Map(service.Root, "spec");
    if (spec is null) return;
    var selector = ReadStringMap(Map(spec, "selector"));
    var matching = podSpecs.Where(p => p.Owner.Namespace == service.Namespace &&
      selector.All(pair => p.Labels.TryGetValue(pair.Key, out var value) && value == pair.Value)).ToList();
    if (selector.Count == 0)
      errors.Add($"{service.Display} has no selector");
    else if (matching.Count == 0)
      errors.Add($"{service.Display} selector matches no pod template in namespace '{service.Namespace}'");
    if (List(spec, "ports") is not { } ports) return;
    foreach (var port in ports.OfType<Dictionary<string, object?>>())
    {
      var targetRaw = Scalar(port, "targetPort");
      if (targetRaw is null || !int.TryParse(targetRaw, out var targetPort) || matching.Count == 0) continue;
      if (!matching.Any(p => p.ContainerPorts.Contains(targetPort)))
        errors.Add($"{service.Display} port {Scalar(port, "port")} targets containerPort {targetPort} which no selected Deployment exposes");
    }
  }

  private static void CheckNetworkPolicy(
    KubeObject policy, IReadOnlyDictionary<string, Dictionary<string, string>> namespaces,
    IReadOnlyList<PodSpec> podSpecs, List<string> errors)
  {
    var spec = Map(policy.Root, "spec");
    if (spec is null) return;
    CheckPodSelector(spec);
    if (List(spec, "ingress") is { } ingress)
      foreach (var rule in ingress.OfType<Dictionary<string, object?>>()) CheckPeers(rule, "from");
    if (List(spec, "egress") is { } egress)
      foreach (var rule in egress.OfType<Dictionary<string, object?>>()) CheckPeers(rule, "to");

    void CheckPeers(Dictionary<string, object?> rule, string direction)
    {
      if (List(rule, direction) is not { } peers) return;
      foreach (var peer in peers.OfType<Dictionary<string, object?>>())
      {
        if (peer.TryGetValue("namespaceSelector", out var nsSelector) &&
            nsSelector is Dictionary<string, object?> nsMap &&
            Map(nsMap, "matchLabels") is { } matchLabels)
        {
          var labels = ReadStringMap(matchLabels);
          var ours = labels.Where(p => p.Key.StartsWith("treealarm.dev/", StringComparison.Ordinal)).ToList();
          if (ours.Count > 0 && !namespaces.Values.Any(candidate =>
                ours.All(pair => candidate.TryGetValue(pair.Key, out var value) && value == pair.Value)))
          {
            errors.Add($"{policy.Display} namespace selector labels ({string.Join(", ", ours.Select(p => $"{p.Key}={p.Value}"))}) match no rendered Namespace");
          }
        }
        if (peer.TryGetValue("podSelector", out var podSelector) && podSelector is Dictionary<string, object?> podMap)
          CheckPodSelector(podMap);
      }
    }

    void CheckPodSelector(Dictionary<string, object?> node)
    {
      if (!node.TryGetValue("podSelector", out var raw) || raw is not Dictionary<string, object?> map) return;
      // `podSelector: {}` selects every pod; non-empty matchLabels must match a rendered pod.
      var labels = ReadStringMap(Map(map, "matchLabels"));
      if (labels.Count == 0) return;
      if (!podSpecs.Any(p => p.Owner.Namespace == policy.Namespace &&
            labels.All(pair => p.Labels.TryGetValue(pair.Key, out var value) && value == pair.Value)))
      {
        errors.Add($"{policy.Display} pod selector matches no pod template in namespace '{policy.Namespace}'");
      }
    }
  }

  private static void CheckDnsReferences(
    IReadOnlyList<KubeObject> objects,
    IReadOnlyDictionary<string, Dictionary<string, string>> namespaces,
    IReadOnlyDictionary<string, Dictionary<string, KubeObject>> services,
    List<string> errors)
  {
    var reported = new HashSet<string>(StringComparer.Ordinal);
    foreach (var obj in objects)
    {
      var strings = new List<string>();
      CollectStrings(obj.Root, strings);
      if (obj.Kind == "Secret" && Map(obj.Root, "data") is { } data)
      {
        foreach (var value in data.Values.OfType<string>())
        {
          try
          {
            strings.Add(Encoding.UTF8.GetString(Convert.FromBase64String(value)));
          }
          catch (FormatException)
          {
            // Not base64: the raw value has already been collected.
          }
        }
      }
      foreach (var text in strings)
      {
        foreach (Match match in DnsReference().Matches(text))
        {
          var host = match.Groups[1].Value;
          var ns = match.Groups[2].Value;
          var port = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : (int?)null;
          var key = $"{obj.Display}|{obj.Namespace}|{host}.{ns}|{port}";
          if (!reported.Add(key)) continue;
          if (!namespaces.ContainsKey(ns) ||
              !services.TryGetValue(ns, out var byName) ||
              !byName.TryGetValue(host, out var service))
          {
            errors.Add($"{obj.Display} in namespace '{obj.Namespace}' references Service '{host}' in namespace '{ns}' that is not rendered");
            continue;
          }
          if (port is not null && !ServicePorts(service).Contains(port.Value))
            errors.Add($"{obj.Display} in namespace '{obj.Namespace}' references port {port.Value} of Service '{host}' in namespace '{ns}', which the Service does not expose");
        }
      }
    }
  }

  private static HashSet<int> ServicePorts(KubeObject service)
  {
    var ports = new HashSet<int>();
    var spec = Map(service.Root, "spec");
    if (spec is null || List(spec, "ports") is not { } list) return ports;
    foreach (var item in list.OfType<Dictionary<string, object?>>())
    {
      if (int.TryParse(Scalar(item, "port"), out var port)) ports.Add(port);
    }
    return ports;
  }

  private static void CollectStrings(object? node, List<string> output)
  {
    switch (node)
    {
      case string value:
        output.Add(value);
        break;
      case Dictionary<string, object?> map:
        foreach (var value in map.Values) CollectStrings(value, output);
        break;
      case List<object?> list:
        foreach (var item in list) CollectStrings(item, output);
        break;
    }
  }

  private static Dictionary<string, Dictionary<string, KubeObject>> ObjectsByNamespace(IEnumerable<KubeObject> objects)
  {
    var result = new Dictionary<string, Dictionary<string, KubeObject>>(StringComparer.Ordinal);
    foreach (var obj in objects)
    {
      if (!result.TryGetValue(obj.Namespace, out var byName))
        result[obj.Namespace] = byName = new Dictionary<string, KubeObject>(StringComparer.Ordinal);
      byName.TryAdd(obj.Name, obj);
    }
    return result;
  }

  private static Dictionary<string, HashSet<string>> NamesByNamespace(IEnumerable<KubeObject> objects)
  {
    var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (var obj in objects)
    {
      if (!result.TryGetValue(obj.Namespace, out var names))
        result[obj.Namespace] = names = new HashSet<string>(StringComparer.Ordinal);
      names.Add(obj.Name);
    }
    return result;
  }

  private static HashSet<string> ReadDataKeys(Dictionary<string, object?> root)
  {
    var keys = new HashSet<string>(StringComparer.Ordinal);
    foreach (var section in new[] { "data", "stringData" })
    {
      if (Map(root, section) is { } data)
        foreach (var key in data.Keys) keys.Add(key);
    }
    return keys;
  }

  private static Dictionary<string, string> ReadLabels(Dictionary<string, object?>? metadata) =>
    ReadStringMap(metadata is null ? null : Map(metadata, "labels"));

  private static Dictionary<string, string> ReadStringMap(Dictionary<string, object?>? map)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    if (map is null) return result;
    foreach (var (key, value) in map)
    {
      if (value is string text) result[key] = text;
    }
    return result;
  }

  private static string? Scalar(Dictionary<string, object?>? map, string key) =>
    map is not null && map.TryGetValue(key, out var value) && value is string text ? text : null;

  private static Dictionary<string, object?>? Map(Dictionary<string, object?>? map, string key) =>
    map is not null && map.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;

  private static List<object?>? List(Dictionary<string, object?>? map, string key) =>
    map is not null && map.TryGetValue(key, out var value) ? value as List<object?> : null;

  [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
  private static partial Regex DnsLabel();

  [GeneratedRegex(@"\b([a-z0-9](?:[-a-z0-9]*[a-z0-9])?)\.([a-z0-9](?:[-a-z0-9]*[a-z0-9])?)\.svc\.cluster\.local(?::(\d+))?", RegexOptions.CultureInvariant)]
  private static partial Regex DnsReference();
}

/// <summary>Minimal YAML reader for the Kubernetes manifests this renderer emits: block mappings
/// and sequences, quoted and plain scalars, inline flow maps/lists and block scalars. It is not a
/// general YAML parser: anchors, tags and multi-document streams are not handled.</summary>
internal static class ManifestYaml
{
  public static Dictionary<string, object?> ParseMapping(string text)
  {
    var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    var index = 0;
    SkipBlank(lines, ref index);
    if (index >= lines.Length) throw new YamlParseException("a document is empty");
    var value = ParseBlock(lines, ref index, Indent(lines[index]));
    return value as Dictionary<string, object?>
      ?? throw new YamlParseException("the document root is not a mapping");
  }

  private static void SkipBlank(string[] lines, ref int index)
  {
    while (index < lines.Length && string.IsNullOrWhiteSpace(lines[index])) index++;
  }

  private static int Indent(string line)
  {
    var count = 0;
    while (count < line.Length && line[count] == ' ') count++;
    return count;
  }

  private static object? ParseBlock(string[] lines, ref int index, int indent)
  {
    SkipBlank(lines, ref index);
    if (index >= lines.Length) return null;
    var line = lines[index];
    var currentIndent = Indent(line);
    if (currentIndent < indent) return null;
    var content = line[currentIndent..];
    if (content == "-" || content.StartsWith("- ", StringComparison.Ordinal))
      return ParseSequence(lines, ref index, currentIndent);
    return ParseMapping(lines, ref index, currentIndent);
  }

  private static Dictionary<string, object?> ParseMapping(string[] lines, ref int index, int indent)
  {
    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
    while (true)
    {
      SkipBlank(lines, ref index);
      if (index >= lines.Length) break;
      var line = lines[index];
      var currentIndent = Indent(line);
      if (currentIndent < indent) break;
      if (currentIndent > indent)
        throw new YamlParseException($"unexpected indentation at line {index + 1}");
      var content = line[indent..];
      if (content == "-" || content.StartsWith("- ", StringComparison.Ordinal)) break;
      var split = SplitKeyValue(content);
      if (split is null)
        throw new YamlParseException($"expected 'key: value' at line {index + 1}");
      index++;
      map[split.Value.Key] = ParseValue(lines, ref index, indent, split.Value.Value);
    }
    return map;
  }

  private static object? ParseValue(string[] lines, ref int index, int keyIndent, string raw)
  {
    var value = raw.Trim();
    if (value is "|" or "|-" or "|+" or ">" or ">-" or ">+")
    {
      var content = new StringBuilder();
      var blockIndent = -1;
      while (index < lines.Length)
      {
        var line = lines[index];
        if (string.IsNullOrWhiteSpace(line)) { content.Append('\n'); index++; continue; }
        var lineIndent = Indent(line);
        if (lineIndent <= keyIndent) break;
        if (blockIndent < 0) blockIndent = lineIndent;
        content.Append(line.Length >= blockIndent ? line[blockIndent..] : "").Append('\n');
        index++;
      }
      return content.ToString().TrimEnd('\n');
    }
    if (value.Length > 0) return ParseScalarOrFlow(value);
    SkipBlank(lines, ref index);
    if (index >= lines.Length) return null;
    var next = lines[index];
    var nextIndent = Indent(next);
    if (nextIndent > keyIndent)
      return ParseBlock(lines, ref index, nextIndent);
    if (nextIndent == keyIndent)
    {
      var content = next[nextIndent..];
      if (content == "-" || content.StartsWith("- ", StringComparison.Ordinal))
        return ParseSequence(lines, ref index, keyIndent);
    }
    return null;
  }

  private static List<object?> ParseSequence(string[] lines, ref int index, int indent)
  {
    var list = new List<object?>();
    while (true)
    {
      SkipBlank(lines, ref index);
      if (index >= lines.Length) break;
      var line = lines[index];
      var currentIndent = Indent(line);
      if (currentIndent != indent) break;
      var content = line[indent..];
      if (content != "-" && !content.StartsWith("- ", StringComparison.Ordinal)) break;
      var rest = content.Length > 2 ? content[2..].Trim() : "";
      index++;
      if (rest.Length == 0)
      {
        SkipBlank(lines, ref index);
        if (index < lines.Length && Indent(lines[index]) > indent)
          list.Add(ParseBlock(lines, ref index, Indent(lines[index])));
        else
          list.Add(null);
        continue;
      }
      var split = SplitKeyValue(rest);
      if (split is not null && !rest.StartsWith('{') && !rest.StartsWith('['))
      {
        var itemMap = new Dictionary<string, object?>(StringComparer.Ordinal);
        var itemIndent = indent + 2;
        itemMap[split.Value.Key] = ParseValue(lines, ref index, itemIndent, split.Value.Value);
        while (true)
        {
          SkipBlank(lines, ref index);
          if (index >= lines.Length) break;
          var nextLine = lines[index];
          var nextIndent = Indent(nextLine);
          if (nextIndent != itemIndent) break;
          var nextContent = nextLine[itemIndent..];
          if (nextContent == "-" || nextContent.StartsWith("- ", StringComparison.Ordinal)) break;
          var nextSplit = SplitKeyValue(nextContent);
          if (nextSplit is null) break;
          index++;
          itemMap[nextSplit.Value.Key] = ParseValue(lines, ref index, itemIndent, nextSplit.Value.Value);
        }
        list.Add(itemMap);
      }
      else
      {
        list.Add(ParseScalarOrFlow(rest));
      }
    }
    return list;
  }

  private static (string Key, string Value)? SplitKeyValue(string content)
  {
    var quote = '\0';
    for (var i = 0; i < content.Length; i++)
    {
      var ch = content[i];
      if (quote != '\0')
      {
        if (quote == '"' && ch == '\\') { i++; continue; }
        if (ch == quote)
        {
          if (quote == '\'' && i + 1 < content.Length && content[i + 1] == '\'') { i++; continue; }
          quote = '\0';
        }
        continue;
      }
      if (ch is '"' or '\'') { quote = ch; continue; }
      if (ch != ':') continue;
      if (i + 1 < content.Length && content[i + 1] != ' ' && content[i + 1] != '\t') continue;
      var key = content[..i].Trim();
      if (key.Length == 0) return null;
      return (key, content[(i + 1)..].Trim());
    }
    return null;
  }

  private static object? ParseScalarOrFlow(string raw)
  {
    var value = raw.Trim();
    if (value.StartsWith('{') && value.EndsWith('}'))
      return ParseFlowMap(value[1..^1]);
    if (value.StartsWith('[') && value.EndsWith(']'))
      return ParseFlowList(value[1..^1]);
    return ParsePlainScalar(value);
  }

  private static Dictionary<string, object?> ParseFlowMap(string inner)
  {
    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
    foreach (var entry in SplitFlowItems(inner))
    {
      var split = SplitKeyValue(entry);
      if (split is null) continue;
      map[split.Value.Key] = ParseScalarOrFlow(split.Value.Value);
    }
    return map;
  }

  private static List<object?> ParseFlowList(string inner)
  {
    var list = new List<object?>();
    foreach (var item in SplitFlowItems(inner))
      list.Add(ParseScalarOrFlow(item));
    return list;
  }

  private static IEnumerable<string> SplitFlowItems(string inner)
  {
    var start = 0;
    var depth = 0;
    var quote = '\0';
    for (var i = 0; i < inner.Length; i++)
    {
      var ch = inner[i];
      if (quote != '\0')
      {
        if (quote == '"' && ch == '\\') { i++; continue; }
        if (ch == quote) quote = '\0';
        continue;
      }
      if (ch is '"' or '\'') { quote = ch; continue; }
      if (ch is '{' or '[') { depth++; continue; }
      if (ch is '}' or ']') { depth--; continue; }
      if (ch != ',' || depth != 0) continue;
      var item = inner[start..i].Trim();
      if (item.Length > 0) yield return item;
      start = i + 1;
    }
    var last = inner[start..].Trim();
    if (last.Length > 0) yield return last;
  }

  private static string ParsePlainScalar(string value)
  {
    if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
    {
      try { return JsonSerializer.Deserialize<string>(value) ?? ""; }
      catch (JsonException) { return value[1..^1]; }
    }
    if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
      return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
    return value;
  }
}

/// <summary>Thrown when a rendered manifest does not parse as the manifest YAML subset.</summary>
internal sealed class YamlParseException(string message) : Exception(message);
