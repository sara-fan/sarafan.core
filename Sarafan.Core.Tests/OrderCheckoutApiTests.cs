// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of the Sarafan application

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sarafan.Core.Data;
using Sarafan.Core.Models;
using Sarafan.Core.RestModels;
using Sarafan.Core.Services;

namespace Sarafan.Core.Tests;

public sealed partial class OrderProductApiTests
{
    private static CustomerProfileUpdateRequest CheckoutProfile() => new()
    {
        FirstName = "Пётр",
        LastName = "Петров",
        Email = "test@example.com",
        Patronymic = null,
        PassportSeries = "1234",
        PassportNumber = "123456",
        PassportIssueDate = new(2010, 2, 3),
        PassportIssuedBy = "МВД",
        Inn = "000000000184"
    };

    private async Task<OrderDto> ReadyForCheckout(decimal? customsAmount = null)
    {
        using var response = await Create(Guid.NewGuid()); response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<OrderDto>())!;
        await using var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Orders.SingleAsync();
        var now = DateTimeOffset.UtcNow;
        foreach (var kind in new[] { ServiceKind.UsWarehouseExpenses, ServiceKind.InternationalDelivery, ServiceKind.ServiceCommission, ServiceKind.DomesticDelivery })
            db.ServiceCatalogueEntries.Add(new(kind, PriceMethod.Fixed, null, null, null, 10m, Currency.Rub, null, null, now));
        await db.SaveChangesAsync();
        if (customsAmount is { } amount)
            db.ServiceCatalogueEntries.Add(new(ServiceKind.CustomsPayments, PriceMethod.Fixed, null, null, null, amount, Currency.Rub, null, null, now));
        await db.SaveChangesAsync();
        var calculation = await OrderPriceCalculator.CalculateAsync(db, row, now, OrderPricingInputs.Empty, null, default);
        row.UpdatePricing(now, true);
        db.OrderPricingSnapshots.Add(new() { Order = row, At = now, ValidUntil = now.AddHours(1), Payload = JsonSerializer.Serialize(calculation, new JsonSerializerOptions(JsonSerializerDefaults.Web)) });
        await db.SaveChangesAsync();
        return (await _customer.GetFromJsonAsync<OrderDto>("/api/v1/orders/" + result.OrderNumber))!;
    }
    [Test]
    public async Task CheckoutEndpointPersistsCustomerDetailsAndRetainsOrderSnapshot()
    {
        var order = await ReadyForCheckout();
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        var request = new OrderCheckoutRequest
        {
            ExpectedUpdatedAt = order.UpdatedAt,
            Delivery = "courier",
            Profile = CheckoutProfile()
        };
        using var anonymous = IntegrationTestEnvironment.Factory.CreateClient();
        using var unauthorized = await anonymous.PostAsJsonAsync(path, request);
        Assert.That(unauthorized.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var address = new CustomerDeliveryAddress(" 123456 ", " Москва ", " Улица, 1 ");
        using var addressResponse = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", address);
        addressResponse.EnsureSuccessStatusCode();
        var addressCustomer = (await addressResponse.Content.ReadFromJsonAsync<CustomerDto>())!;
        Assert.That(addressCustomer.Profile.PostalCode, Is.EqualTo("123456"));
        Assert.That(addressCustomer.Profile.FirstName, Is.EqualTo(_session.Customer.Profile.FirstName));
        request.ExpectedDeliveryAddress = address.Normalize();
        using var savedResponse = await _customer.PostAsJsonAsync(path, request); savedResponse.EnsureSuccessStatusCode();
        var body = await savedResponse.Content.ReadAsStringAsync();
        Assert.That(body, Does.Not.Contain("recipientPhone").And.Not.Contain("birthDate").And.Not.Contain("passportDepartmentCode"));
        var saved = (await savedResponse.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.That(saved.Checkout!.Profile.Phone, Is.EqualTo(_session.Customer.Phone));
        Assert.That(saved.Pricing.TotalRub, Is.EqualTo(order.Pricing.TotalRub));
        Assert.That(saved.Pricing.DomesticDeliveryRub, Is.EqualTo(10));
        Assert.That(savedResponse.Headers.CacheControl!.NoStore, Is.True);
        var customer = (await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!;
        Assert.That(customer.Phone, Is.EqualTo(_session.Customer.Phone));
        Assert.That(customer.Profile.FirstName, Is.EqualTo("Пётр"));
        await using (var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await database.Customers.AsNoTracking().SingleAsync(row => row.Id == customer.Id);
            Assert.That(persisted.FirstName, Is.EqualTo("Пётр"));
            Assert.That(persisted.Inn, Is.EqualTo("000000000184"));
        }
        using var oldProfileUpdate = await _customer.PutAsJsonAsync("/api/v1/customers/me", new CustomerProfileUpdateRequest { FirstName = "Новый", LastName = "Петров" });
        oldProfileUpdate.EnsureSuccessStatusCode();
        var updated = (await oldProfileUpdate.Content.ReadFromJsonAsync<CustomerDto>())!;
        Assert.That(updated.Phone, Is.EqualTo(_session.Customer.Phone));
        Assert.That(updated.Profile.FirstName, Is.EqualTo("Новый"));
        Assert.That((await _customer.GetFromJsonAsync<OrderDto>("/api/v1/orders/" + order.OrderNumber))!.Checkout!.Profile.FirstName, Is.EqualTo("Пётр"));
        using var stale = await _customer.PostAsJsonAsync(path, request);
        await Problem(stale, HttpStatusCode.Conflict, "order_update_conflict");
    }
    [Test]
    public async Task CheckoutValidatesPrefilledInnBeforeWritingAndAllowsCorrectedRetry()
    {
        var order = await ReadyForCheckout();
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        await using var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var customer = await db.Customers.SingleAsync(row => row.Id == _session.Customer.Id);
        customer.Inn = "000000000185";
        await db.SaveChangesAsync();
        var before = CustomerProfileDto.From(customer);
        var request = new OrderCheckoutRequest
        {
            ExpectedUpdatedAt = order.UpdatedAt,
            Delivery = "courier",
            ExpectedDeliveryAddress = new(null, null, null),
            DeliveryAddress = new("123456", "Москва", "Адрес"),
            Profile = CheckoutProfile()
        };
        request.Profile.Inn = customer.Inn;
        using var rejected = await _customer.PostAsJsonAsync(path, request);
        Assert.That(await rejected.Content.ReadAsStringAsync(), Does.Not.Contain(customer.Inn));
        var error = await Problem(rejected, HttpStatusCode.BadRequest, "validation_failed");
        Assert.That(error.Errors!["profile.inn"], Is.EqualTo(new[] { "Проверьте ИНН." }));
        await db.Entry(customer).ReloadAsync();
        Assert.That(CustomerProfileDto.From(customer), Is.EqualTo(before));
        Assert.That((await db.Orders.SingleAsync()).CheckoutData, Is.Null);
        Assert.That(await db.Set<OrderHistoryEvent>().AnyAsync(row => row.Kind == OrderHistoryKind.CheckoutSaved), Is.False);

        request.Profile.Inn = " 000000000184";
        using var padded = await _customer.PostAsJsonAsync(path, request);
        var formatError = await Problem(padded, HttpStatusCode.BadRequest, "validation_failed");
        Assert.That(formatError.Errors!["profile.inn"], Is.EqualTo(new[] { "ИНН физического лица должен содержать 12 цифр." }));

        request.Profile.Inn = "000000000184";
        using var saved = await _customer.PostAsJsonAsync(path, request);
        saved.EnsureSuccessStatusCode();
        var result = (await saved.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.That(result.Checkout!.Profile.Inn, Is.EqualTo(request.Profile.Inn));
        await db.Entry(customer).ReloadAsync();
        Assert.That(customer.Inn, Is.EqualTo(request.Profile.Inn));
    }

    [Test]
    public async Task CheckoutReturnsStructuredValidationWithoutProfileOrOrderWrites()
    {
        var order = await ReadyForCheckout();
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        using var response = await _customer.PostAsJsonAsync(path, new OrderCheckoutRequest { ExpectedUpdatedAt = order.UpdatedAt, Profile = new() });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var error = (await response.Content.ReadFromJsonAsync<SarafanProblemDetails>())!;
        Assert.That(error.Code, Is.EqualTo("validation_failed"));
        Assert.That(error.Errors, Does.ContainKey("profile.firstName"));
        Assert.That(error.Errors!["profile.inn"], Is.EqualTo(new[] { "Укажите ИНН." }));
        Assert.That(error.Errors, Does.ContainKey("delivery"));
        Assert.That((await _customer.GetFromJsonAsync<OrderDto>("/api/v1/orders/" + order.OrderNumber))!.Checkout, Is.Null);
        using var unknown = await _customer.PostAsJsonAsync("/api/v1/orders/00000000-1/checkout", new OrderCheckoutRequest { Profile = new() });
        await Problem(unknown, HttpStatusCode.NotFound, "resource_not_found");
    }

    [TestCase(null, "Москва", "Улица", "postalCode")]
    [TestCase("123456", " ", "Улица", "city")]
    [TestCase("123456", "Москва", null, "address")]
    public async Task DeliveryAddressEndpointRequiresAllFields(string? postal, string? city, string? address, string field)
    {
        using var response = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", new CustomerDeliveryAddress(postal, city, address));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var error = (await response.Content.ReadFromJsonAsync<SarafanProblemDetails>())!;
        Assert.That(error.Errors, Does.ContainKey(field));
        Assert.That((await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!.Profile.Address, Is.Null);
    }
    [Test]
    public async Task DeliveryAddressEndpointRequiresAuthentication()
    {
        using var anonymous = IntegrationTestEnvironment.Factory.CreateClient();
        using var response = await anonymous.PutAsJsonAsync("/api/v1/customers/me/delivery-address", new CustomerDeliveryAddress("123456", "Москва", "Улица"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task DeliveryAddressRequiresCurrentConsentAndPreservesUnrelatedProfileData()
    {
        var before = new CustomerProfileUpdateRequest { FirstName = "Иван", LastName = "Иванов", Email = "test@example.com", PassportNumber = "123456", Inn = "000000000184" };
        using var profileResponse = await _customer.PutAsJsonAsync("/api/v1/customers/me", before);
        profileResponse.EnsureSuccessStatusCode();
        var original = (await profileResponse.Content.ReadFromJsonAsync<CustomerDto>())!;
        var address = new CustomerDeliveryAddress("123456", "Москва", "Улица");
        using var savedResponse = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", address);
        savedResponse.EnsureSuccessStatusCode();
        var saved = (await savedResponse.Content.ReadFromJsonAsync<CustomerDto>())!;
        Assert.That(saved.Profile, Is.EqualTo(original.Profile with { PostalCode = address.PostalCode, City = address.City, Address = address.Address }));
        await using (var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var consent = await db.ConsentEvents.Where(row => row.CustomerId == original.Id && row.Kind == LegalDocumentKind.PersonalDataConsent).OrderByDescending(row => row.Id).FirstAsync();
            consent.Decision = "withdraw";
            await db.SaveChangesAsync();
        }
        using var rejected = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", address with { Address = "Новый адрес" });
        await Problem(rejected, HttpStatusCode.Conflict, "personal_data_consent_required");
        Assert.That((await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!.Profile, Is.EqualTo(saved.Profile));
    }

    [TestCase("postalCode", 20)]
    [TestCase("city", 150)]
    [TestCase("address", 500)]
    public async Task DeliveryAddressEnforcesExistingLengthLimits(string field, int maximum)
    {
        var address = new CustomerDeliveryAddress("123456", "Москва", "Улица");
        address = field switch
        {
            "postalCode" => address with { PostalCode = new string('1', maximum + 1) },
            "city" => address with { City = new string('а', maximum + 1) },
            _ => address with { Address = new string('а', maximum + 1) }
        };
        using var response = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", address);
        var error = (await response.Content.ReadFromJsonAsync<SarafanProblemDetails>())!;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(error.Errors, Does.ContainKey(field));
    }
    [Test]
    public async Task CheckoutEndpointSavesInlineAddressAndReturnsAddressFieldValidation()
    {
        var order = await ReadyForCheckout();
        var customer = (await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!;
        var request = new OrderCheckoutRequest
        {
            ExpectedUpdatedAt = order.UpdatedAt,
            Delivery = "courier",
            ExpectedDeliveryAddress = new(customer.Profile.PostalCode, customer.Profile.City, customer.Profile.Address),
            DeliveryAddress = new("", "Казань", "Новый адрес"),
            Profile = CheckoutProfile()
        };
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        using var invalid = await _customer.PostAsJsonAsync(path, request);
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var problem = (await invalid.Content.ReadFromJsonAsync<SarafanProblemDetails>())!;
        Assert.That(problem.Errors, Does.ContainKey("deliveryAddress.postalCode"));
        Assert.That((await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!.Profile, Is.EqualTo(customer.Profile));
        request.DeliveryAddress = request.DeliveryAddress with { PostalCode = "654321" };
        using var response = await _customer.PostAsJsonAsync(path, request);
        response.EnsureSuccessStatusCode();
        var saved = (await response.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.That(saved.Checkout!.Delivery.Destination, Is.EqualTo("654321, Казань, Новый адрес"));
        var updated = (await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!;
        Assert.That(updated.Profile.Address, Is.EqualTo("Новый адрес"));
        Assert.That(updated.Profile.FirstName, Is.EqualTo("Пётр"));
    }

    [Test]
    public async Task StaffOrderDeliveryUsesCheckoutSnapshotInsteadOfCurrentProfileAddress()
    {
        var order = await ReadyForCheckout();
        var firstAddress = new CustomerDeliveryAddress("123456", "Москва", "Адрес при оформлении");
        using var profileResponse = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address", firstAddress);
        profileResponse.EnsureSuccessStatusCode();
        var unselected = await Details(order.OrderNumber);
        Assert.That(unselected.Delivery, Is.Null);
        var request = new OrderCheckoutRequest
        {
            ExpectedUpdatedAt = order.UpdatedAt,
            Delivery = "courier",
            ExpectedDeliveryAddress = firstAddress,
            Profile = CheckoutProfile()
        };
        using var checkoutResponse = await _customer.PostAsJsonAsync("/api/v1/orders/" + order.OrderNumber + "/checkout", request);
        checkoutResponse.EnsureSuccessStatusCode();
        var saved = (await checkoutResponse.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.That((await Details(order.OrderNumber)).Delivery, Is.EqualTo(saved.Checkout!.Delivery));
        using var changedProfile = await _customer.PutAsJsonAsync("/api/v1/customers/me/delivery-address",
            new CustomerDeliveryAddress("654321", "Казань", "Более поздний адрес профиля"));
        changedProfile.EnsureSuccessStatusCode();
        using var staffResponse = await _staff.GetAsync("/api/v1/backoffice/orders/" + order.OrderNumber);
        staffResponse.EnsureSuccessStatusCode();
        Assert.That(staffResponse.Headers.CacheControl!.NoStore, Is.True);
        var staff = (await staffResponse.Content.ReadFromJsonAsync<BackofficeOrderDetailsDto>())!;
        Assert.That(staff.Delivery, Is.EqualTo(saved.Checkout.Delivery));
        Assert.That(staff.Customer.PassportNumber, Is.EqualTo("123456"));
        Assert.That(staff.Customer.PassportIssueDate, Is.EqualTo(new DateOnly(2010, 2, 3)));
        using var json = JsonDocument.Parse(await staffResponse.Content.ReadAsStringAsync());
        var customer = json.RootElement.GetProperty("customer");
        Assert.That(customer.TryGetProperty("postalCode", out _), Is.False);
        Assert.That(customer.TryGetProperty("city", out _), Is.False);
        Assert.That(customer.TryGetProperty("address", out _), Is.False);
        Assert.That(json.RootElement.TryGetProperty("checkout", out _), Is.False);
        Assert.That(json.RootElement.GetProperty("delivery").GetProperty("destination").GetString(), Is.EqualTo(saved.Checkout.Delivery.Destination));
    }

    [Test]
    public async Task StaffOrderDeliveryPreservesHistoricalTestCourierDestination()
    {
        var order = await ReadyForCheckout();
        var legacy = new OrderCheckoutDto(_session.Customer.Profile,
            new("courier", "Курьерская доставка", "Тестовый адрес: Москва, Тестовая улица, 1"));
        await using (var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await database.Orders.SingleAsync();
            row.SaveCheckout(JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web)), DateTimeOffset.UtcNow);
            await database.SaveChangesAsync();
        }
        Assert.That((await Details(order.OrderNumber)).Delivery, Is.EqualTo(legacy.Delivery));
    }

    [Test]
    public async Task CheckoutReadIsAuthenticatedAndDoesNotPersistOrRecalculate()
    {
        var order = await ReadyForCheckout();
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        using var anonymous = IntegrationTestEnvironment.Factory.CreateClient();
        using var denied = await anonymous.GetAsync(path);
        Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var response = await _customer.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
        var read = (await response.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.That(read.Pricing.DomesticDeliveryRub, Is.EqualTo(10));
        Assert.That(read.Pricing.TotalRub, Is.EqualTo(order.Pricing.TotalRub));
        Assert.That(read.UpdatedAt, Is.EqualTo(order.UpdatedAt));
        Assert.That(read.Checkout, Is.Null);
        var ordinary = (await _customer.GetFromJsonAsync<OrderDto>("/api/v1/orders/" + order.OrderNumber))!;
        Assert.That(ordinary.Pricing.DomesticDeliveryRub, Is.Null);
        var profile = (await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!;
        Assert.That(profile.Profile.Address, Is.Null);
        await using var scope = IntegrationTestEnvironment.Factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.That(await database.Set<OrderHistoryEvent>().CountAsync(row => row.Kind == OrderHistoryKind.CheckoutSaved), Is.Zero);
        using var missing = await _customer.GetAsync("/api/v1/orders/99999999-1/checkout");
        await Problem(missing, HttpStatusCode.NotFound, "resource_not_found");
        using var opsResponse = await _customer.GetAsync("/api/v1/orders/ops");
        using var opsBody = JsonDocument.Parse(await opsResponse.Content.ReadAsStringAsync());
        var choices = opsBody.RootElement.GetProperty("checkoutDeliveries");
        Assert.That(choices.GetArrayLength(), Is.EqualTo(1));
        Assert.That(choices[0].GetProperty("routeAlias").GetString(), Is.EqualTo("courier"));
    }

    [Test]
    public async Task CheckoutEndpointRejectsIncompleteFieldsAndPickupWithoutWrites()
    {
        var order = await ReadyForCheckout();
        var path = "/api/v1/orders/" + order.OrderNumber + "/checkout";
        var request = new OrderCheckoutRequest
        {
            ExpectedUpdatedAt = order.UpdatedAt,
            Delivery = "courier",
            ExpectedDeliveryAddress = new(null, null, null),
            DeliveryAddress = new("123456", "Москва", "Адрес"),
            Profile = new() { FirstName = "Иван", LastName = "Иванов" }
        };
        using var response = await _customer.PostAsJsonAsync(path, request);
        await Problem(response, HttpStatusCode.BadRequest, "validation_failed");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = body.RootElement.GetProperty("errors");
        foreach (var field in new[] { "email", "passportSeries", "passportNumber", "passportIssuedBy", "passportIssueDate", "inn" })
            Assert.That(errors.TryGetProperty("profile." + field, out _), Is.True);
        request.Profile = CheckoutProfile();
        request.Delivery = "pickup";
        using var pickup = await _customer.PostAsJsonAsync(path, request);
        await Problem(pickup, HttpStatusCode.BadRequest, "validation_failed");
        var unchanged = (await _customer.GetFromJsonAsync<OrderDto>("/api/v1/orders/" + order.OrderNumber))!;
        Assert.That(unchanged.Checkout, Is.Null);
        Assert.That(unchanged.UpdatedAt, Is.EqualTo(order.UpdatedAt));
        Assert.That((await _customer.GetFromJsonAsync<CustomerDto>("/api/v1/customers/me"))!.Profile.Address, Is.Null);
    }

}
