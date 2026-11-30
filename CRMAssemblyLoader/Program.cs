using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace CRMAssemblyLoader
{
    class Program
    {
        // Full type name -> true when the type is a workflow (CodeActivity) activity.
        private static Dictionary<string, bool> Plugins = new Dictionary<string, bool>();
        private static string assemblyName;
        private static string connectionString;
        private static string path;
        private static ServiceClient service;

        static void Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.WriteLine("Not enough arguments");
                Environment.Exit(1);
            }
            connectionString = args[0];
            path = args[1];

            if (!File.Exists(path))
            {
                Console.WriteLine("Can't load assembly");
                Environment.Exit(2);
                return;
            }

            LoadAssemblyInformation();

            var file = File.ReadAllBytes(path);
            try
            {
                service = new ServiceClient(connectionString);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error connecting");
                Console.WriteLine(ex.Message);
                Environment.Exit(1);
                return;
            }
            if (!service.IsReady)
            {
                Console.WriteLine("Error connecting");
                Console.WriteLine(service.LastError);
                Environment.Exit(1);
            }

            QueryExpression query = new QueryExpression("pluginassembly");
            query.ColumnSet = new ColumnSet("pluginassemblyid");
            query.Criteria.AddCondition("name", ConditionOperator.Equal, assemblyName);
            var result = service.RetrieveMultiple(query);

            if (result.Entities.Count == 0)
            {
                Console.WriteLine($"Plug-in assembly '{assemblyName}' is not registered in this environment. Register it before running this tool.");
                Environment.Exit(1);
                return;
            }

            Entity pluginAssembly = result.Entities[0];
            if (pluginAssembly.Id == Guid.Empty)
            {
                Console.WriteLine($"Found plug-in assembly '{assemblyName}' but it returned an empty id; aborting.");
                Environment.Exit(1);
                return;
            }

            List<Entity> currentPlugins = ListPluginSteps(pluginAssembly.Id);
            Dictionary<string, Guid> registeredPluginSteps = new Dictionary<string, Guid>();
            Console.WriteLine("Checking for missing plugins in source assembly");
            foreach (Entity e in currentPlugins)
            {
                string fullName = (string)e["typename"];
                registeredPluginSteps[fullName] = e.Id;
                if (!Plugins.ContainsKey(fullName))
                {
                    Console.WriteLine($"{fullName} not found in assembly");
                    Environment.Exit(1);
                }
            }

            Console.WriteLine("Updating assembly");
            Entity assemblyUpdate = new Entity("pluginassembly", pluginAssembly.Id);
            assemblyUpdate["content"] = Convert.ToBase64String(file);
            service.Update(assemblyUpdate);

            Console.WriteLine("Adding unregistered plugins");
            foreach (var item in Plugins)
            {
                string typeName = item.Key;
                bool isWorkflowActivity = item.Value;

                if (!registeredPluginSteps.TryGetValue(typeName, out var registeredPluginStep))
                {
                    Entity pluginStep = new Entity("plugintype");
                    pluginStep["typename"] = typeName;
                    pluginStep["name"] = typeName;
                    pluginStep["friendlyname"] = Guid.NewGuid().ToString();
                    pluginStep["pluginassemblyid"] = pluginAssembly.ToEntityReference();

                    if (isWorkflowActivity)
                    {
                        pluginStep["workflowactivitygroupname"] = $"{assemblyName} ({assemblyVersion})";
                    }

                    Console.WriteLine($"Registering {typeName}");
                    service.Create(pluginStep);
                }
                else if (isWorkflowActivity)
                {
                    // If it is a workflow step we need to update it so that argument changes are visible in the workflow editor.
                    // The platform validates the type against its assembly on update, so pluginassemblyid must be sent;
                    // without it the server looks up a pluginassembly with an empty id and the update fails.
                    Entity currentStep = service.Retrieve("plugintype", registeredPluginStep, new ColumnSet("typename", "friendlyname", "workflowactivitygroupname"));
                    currentStep["pluginassemblyid"] = pluginAssembly.ToEntityReference();
                    Console.WriteLine($"Refreshing workflow activity {typeName}");
                    service.Update(currentStep);
                }
            }

            Console.WriteLine("All done");
        }

        private static List<Entity> ListPluginSteps(Guid assemblyId)
        {
            QueryExpression query = new QueryExpression("plugintype");
            query.ColumnSet = new ColumnSet(true);
            query.Criteria.AddCondition("pluginassemblyid", ConditionOperator.Equal, assemblyId);

            EntityCollection result = service.RetrieveMultiple(query);
            return result.Entities.ToList();
        }

        private static string assemblyVersion;

        /// <summary>
        /// Reads the target assembly's metadata directly (no assembly loading), so it works regardless of
        /// the framework the plugin assembly was built against and without needing System.Activities present.
        /// </summary>
        private static void LoadAssemblyInformation()
        {
            Plugins = new Dictionary<string, bool>();

            using FileStream fs = File.OpenRead(path);
            using PEReader pe = new PEReader(fs);
            MetadataReader mr = pe.GetMetadataReader();

            AssemblyDefinition asm = mr.GetAssemblyDefinition();
            assemblyName = mr.GetString(asm.Name);
            assemblyVersion = asm.Version.ToString();

            foreach (TypeDefinitionHandle handle in mr.TypeDefinitions)
            {
                TypeDefinition td = mr.GetTypeDefinition(handle);

                // Mirror the previous ExportedTypes filter: public, concrete, non-interface types.
                if ((td.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                {
                    continue;
                }
                if ((td.Attributes & (TypeAttributes.Interface | TypeAttributes.Abstract)) != 0)
                {
                    continue;
                }

                bool isWorkflowActivity = BaseChainContains(mr, td, "System.Activities", "CodeActivity");
                bool isPlugin = ImplementsInterface(mr, td, "Microsoft.Xrm.Sdk", "IPlugin");

                if (!isWorkflowActivity && !isPlugin)
                {
                    continue;
                }

                string ns = mr.GetString(td.Namespace);
                string name = mr.GetString(td.Name);
                string fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                Plugins[fullName] = isWorkflowActivity;
            }
        }

        /// <summary>Walks the base-type chain looking for a base named <paramref name="ns"/>.<paramref name="name"/>.</summary>
        private static bool BaseChainContains(MetadataReader mr, TypeDefinition td, string ns, string name)
        {
            EntityHandle baseHandle = td.BaseType;
            int guard = 0;
            while (!baseHandle.IsNil && guard++ < 100)
            {
                (string ns, string name)? typeName = ResolveTypeName(mr, baseHandle);
                if (typeName is null)
                {
                    break;
                }
                if (typeName.Value.ns == ns && typeName.Value.name == name)
                {
                    return true;
                }

                // Only types defined in this module can be followed further up the chain.
                if (baseHandle.Kind == HandleKind.TypeDefinition)
                {
                    baseHandle = mr.GetTypeDefinition((TypeDefinitionHandle)baseHandle).BaseType;
                }
                else
                {
                    break;
                }
            }
            return false;
        }

        /// <summary>Checks the type and its base chain for an implemented interface named <paramref name="ns"/>.<paramref name="name"/>.</summary>
        private static bool ImplementsInterface(MetadataReader mr, TypeDefinition td, string ns, string name)
        {
            TypeDefinition current = td;
            int guard = 0;
            while (guard++ < 100)
            {
                foreach (InterfaceImplementationHandle ifaceHandle in current.GetInterfaceImplementations())
                {
                    InterfaceImplementation impl = mr.GetInterfaceImplementation(ifaceHandle);
                    (string ns, string name)? typeName = ResolveTypeName(mr, impl.Interface);
                    if (typeName is { } v && v.ns == ns && v.name == name)
                    {
                        return true;
                    }
                }

                if (current.BaseType.Kind == HandleKind.TypeDefinition)
                {
                    current = mr.GetTypeDefinition((TypeDefinitionHandle)current.BaseType);
                }
                else
                {
                    break;
                }
            }
            return false;
        }

        /// <summary>Resolves a TypeDefinition/TypeReference handle to its namespace and name. Returns null for generic specs.</summary>
        private static (string ns, string name)? ResolveTypeName(MetadataReader mr, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    TypeDefinition td = mr.GetTypeDefinition((TypeDefinitionHandle)handle);
                    return (mr.GetString(td.Namespace), mr.GetString(td.Name));
                case HandleKind.TypeReference:
                    TypeReference tr = mr.GetTypeReference((TypeReferenceHandle)handle);
                    return (mr.GetString(tr.Namespace), mr.GetString(tr.Name));
                default:
                    return null;
            }
        }
    }
}
