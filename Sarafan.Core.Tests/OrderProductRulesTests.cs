// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of the Sarafan application

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using System.Reflection;
using Sarafan.Core.Controllers;
using System.Text.Json;
using Sarafan.Core.Models;
using Sarafan.Core.RestModels;
using Sarafan.Core.Services;

namespace Sarafan.Core.Tests;

public sealed class OrderProductRulesTests
{
    private static OrderProductDto Product => new("Товар", new(10, Currency.Usd), 1, null, null, null);

    [TestCase(true)]
    [TestCase(false)]
    public void RecognitionFixturesSupportCompleteAndPartialPrefillWithoutRelabellingCurrency(bool complete)
    {
        var fixture = new ProductPreviewDto("https://shop.example.com/", ProductPreviewDto.RecognizedOutcome)
        {
            Product = new(complete ? "Товар" : null, complete ? new(40, Currency.Eur) : null, 1, "Cherry", null, null)
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var decoded = JsonSerializer.Deserialize<ProductPreviewDto>(JsonSerializer.Serialize(fixture, options), options)!;
        Assert.That(decoded, Is.EqualTo(fixture));
        Assert.That(decoded.Product!.SellerPrice?.Currency, Is.EqualTo(complete ? Currency.Eur : (Currency?)null));
    }

    [Test]
    public void NormalizationPreservesInternalTextAndCase()
    {
        var result = OrderProductRules.Normalize(new()
        {
            ProductName = "  Stanley  H2.0  ",
            StoreName = "  Amazon  ",
            SellerPrice = new(40, Currency.Usd),
            Color = " Cherry Blossom ",
            Size = "  "
        }, 4, "  Тест  заказа  ");
        Assert.That(result, Is.EqualTo(new OrderProductDto("Stanley  H2.0", new(40, Currency.Usd), 4, "Cherry Blossom", null, "Тест  заказа")
        {
            StoreName = "Amazon"
        }));
        Assert.DoesNotThrow(() => OrderProductRules.Validate(result));
        Assert.That(OrderProductRules.Normalize(null, 1, null).ProductName, Is.Null);
    }

    [TestCase(1)]
    [TestCase(4)]
    public void QuantityBoundariesAreValid(int quantity) => Assert.DoesNotThrow(() => OrderProductRules.Validate(Product with { Quantity = quantity }));

    [TestCase(0, "invalid_order_quantity")]
    [TestCase(-1, "invalid_order_quantity")]
    [TestCase(5, "order_quantity_limit_exceeded")]
    [TestCase(int.MaxValue, "order_quantity_limit_exceeded")]
    public void QuantityRejectsInvalidValues(int quantity, string code) => Reject(Product with { Quantity = quantity }, code);

    [Test]
    public void RejectsMissingMoneyWrongCurrencyAndEveryTextBoundary()
    {
        Assert.DoesNotThrow(() => OrderProductRules.Validate(Product with { ProductName = null }));
        Reject(Product with { ProductName = new string('я', 501) }, "invalid_order_product_name");
        Assert.DoesNotThrow(() => OrderProductRules.Validate(Product with { SellerPrice = null }));
        foreach (var amount in new[] { 0m, -1m, 0.001m, 100000000m, decimal.MaxValue })
            Reject(Product with { SellerPrice = new(amount, Currency.Usd) }, "invalid_order_seller_price");
        foreach (var currency in new[] { Currency.Rub, Currency.Eur, (Currency)999 })
            Reject(Product with { SellerPrice = new(10m, currency) }, "invalid_order_seller_price");
        Reject(Product with { Color = new string('я', 201) }, "invalid_order_color");
        Reject(Product with { Size = new string('я', 201) }, "invalid_order_size");
        Reject(Product with { StoreName = new string('я', 201) }, "invalid_order_store_name");
        Reject(Product with { Comment = new string('я', 2001) }, "invalid_order_comment");
        Assert.DoesNotThrow(() => OrderProductRules.Validate(Product with
        {
            ProductName = new string('я', 500),
            SellerPrice = new(99999999.99m, Currency.Usd),
            Color = new string('я', 200),
            Size = new string('я', 200),
            Comment = new string('я', 2000)
        }));
    }

    [Test]
    public void QuantityMessageOutsideOrderCreationUsesStandardDetail()
    {
        var context = new DefaultHttpContext();
        var action = new ControllerActionDescriptor
        {
            ControllerTypeInfo = typeof(OrdersController).GetTypeInfo(),
            ActionName = nameof(OrdersController.Get)
        };
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(action), null));

        var factory = new SarafanProblemDetailsFactory();
        var result = factory.Create(context, 400, "order_quantity_limit_exceeded");

        Assert.That(result.Detail, Is.EqualTo(factory.Create(new DefaultHttpContext(), 400, "order_quantity_limit_exceeded").Detail));
    }

    [Test]
    public void ExactRussianErrorsAreCentralizedAndFieldStructured()
    {
        var factory = new SarafanProblemDetailsFactory();
        var quantity = factory.Create(new DefaultHttpContext(), 400, "order_quantity_limit_exceeded");
        Assert.That(quantity.Detail, Is.EqualTo("Такое количество товара может быть признано коммерческой партией и запрещено к ввозу"));
        Assert.That(quantity.Errors!["quantity"], Is.EqualTo(new[] { quantity.Detail }));
        foreach (var code in new[] { "invalid_order_product_name", "invalid_order_store_name", "invalid_order_seller_price", "invalid_order_color", "invalid_order_size" })
            Assert.That(factory.Create(new DefaultHttpContext(), 400, code).Errors, Has.Count.EqualTo(1));
    }

    [Test]
    public void CurrentProductCanBeCorrectedAndOptionalValuesCleared()
    {
        var now = DateTimeOffset.Parse("2026-09-15T00:00:00Z");
        var order = new Order(1, 1, "https://shop.example.com/", 1, null, Guid.NewGuid(), now);
        order.SetProduct(Product);
        Assert.Throws<InvalidOperationException>(() => order.SetProduct(Product));
        order.CorrectProduct(" Shop ", Product with { Quantity = 4, Color = "Red", Size = "L", Comment = "note" }, now.AddTicks(1));
        Assert.That(order.UpdatedAt, Is.EqualTo(now.AddMicroseconds(1)));
        order.CorrectProduct(null, Product, now.AddSeconds(-1));
        Assert.That(order.UpdatedAt, Is.EqualTo(now.AddMicroseconds(2)));
        Assert.That(OrderService.CurrentProduct(order), Is.EqualTo(Product));
        Assert.That(order.AppliedExchangeRateHistoryId, Is.Null);
    }

    [Test]
    public void StoreCorrectionReplacesAndCanClearTheCurrentValue()
    {
        var now = DateTimeOffset.Parse("2026-09-15T00:00:00Z");
        var order = new Order(1, 1, "https://shop.example.com/", 1, null, Guid.NewGuid(), now);
        order.SetProduct(Product with { StoreName = "Распознанный магазин" });
        Assert.That(order.StoreName, Is.EqualTo("Распознанный магазин"));
        order.CorrectProduct(null, Product, now.AddSeconds(1));

        Assert.That(order.StoreName, Is.Null);
        Assert.That(OrderService.CurrentProduct(order), Is.EqualTo(Product));
    }

    private static void Reject(OrderProductDto product, string code)
        => Assert.That(Assert.Throws<ServiceException>(() => OrderProductRules.Validate(product))!.Code, Is.EqualTo(code));
}
