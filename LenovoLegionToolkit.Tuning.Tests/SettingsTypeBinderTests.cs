using System;
using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Settings;
using Newtonsoft.Json;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public class SettingsTypeBinderTests
{
    public interface IStep;

    public class DelayStep : IStep
    {
        public int Seconds { get; set; }
    }

    public class Planted
    {
        public static int Created { get; private set; }
        public Planted() => Created++;
    }

    public class Store
    {
        public List<IStep> Steps { get; set; } = [];
        public Dictionary<string, object> Parameters { get; set; } = [];
    }

    private static readonly string TestAssembly = typeof(Planted).Assembly.GetName().Name!;
    private static readonly string CoreAssembly = typeof(object).Assembly.GetName().Name!;

    private static JsonSerializerSettings Settings(params Type[] allowed) => new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        SerializationBinder = new SettingsTypeBinder(allowed)
    };

    [Theory]
    [InlineData("")]
    [InlineData(", Version=1.2.3.4, Culture=neutral, PublicKeyToken=null")]
    public void LoadsImplementationsOfAllowedTypes(string assemblySuffix)
    {
        var json = JsonConvert.SerializeObject(new Store { Steps = [new DelayStep { Seconds = 5 }] }, Settings(typeof(IStep)));
        Assert.Contains($"\"$type\":\"{typeof(DelayStep).FullName}, {TestAssembly}\"", json);

        json = json.Replace($", {TestAssembly}\"", $", {TestAssembly}{assemblySuffix}\"");
        var store = JsonConvert.DeserializeObject<Store>(json, Settings(typeof(IStep)))!;

        Assert.Equal(5, Assert.IsType<DelayStep>(Assert.Single(store.Steps)).Seconds);
    }

    [Fact]
    public void LoadsPlainValuesWithoutAnyAllowedType()
    {
        var json = JsonConvert.SerializeObject(new Store { Parameters = { ["Color"] = "255,1,2,3", ["Count"] = 3, ["On"] = true } }, Settings());
        var store = JsonConvert.DeserializeObject<Store>(json, Settings())!;

        Assert.DoesNotContain("$type", json);
        Assert.Equal("255,1,2,3", store.Parameters["Color"]);
        Assert.Equal(3L, store.Parameters["Count"]);
        Assert.Equal(true, store.Parameters["On"]);
    }

    public static TheoryData<string> PlantedValues()
    {
        var planted = $"{typeof(Planted).FullName}, {TestAssembly}";
        return new()
        {
            $$"""{"$type":"{{planted}}"}""",
            $$"""{"$type":"{{typeof(Planted).FullName}}[], {{TestAssembly}}","$values":[{}]}""",
            $$"""{"$type":"System.Collections.Generic.List`1[[{{planted}}]], {{CoreAssembly}}","$values":[{}]}""",
            $$"""{"$type":"System.Object[], {{CoreAssembly}}","$values":[{"$type":"{{planted}}"}]}"""
        };
    }

    [Theory]
    [MemberData(nameof(PlantedValues))]
    public void RefusesOtherTypes(string value)
    {
        var json = $"{{\"Parameters\":{{\"Color\":{value}}}}}";

        foreach (var settings in new[] { Settings(), Settings(typeof(IStep)) })
        {
            var created = Planted.Created;
            Assert.Throws<JsonSerializationException>(() => JsonConvert.DeserializeObject<Store>(json, settings));
            Assert.Equal(created, Planted.Created);

            settings.SerializationBinder = null;
            JsonConvert.DeserializeObject<Store>(json, settings);
            Assert.Equal(created + 1, Planted.Created);
        }
    }
}
