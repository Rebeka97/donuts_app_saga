import 'dart:convert';

import 'package:donuts_app/screens/home/views/orders_screen.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';

void main() {
  testWidgets('shows saga states, failure reasons, and audit entries', (
    WidgetTester tester,
  ) async {
    final client = MockClient((request) async {
      expect(request.url.path, '/orders');
      return http.Response(
        jsonEncode([
          {
            'orderId': 'completed-order',
            'totalAmount': 6.99,
            'state': 3,
            'createdAt': '2026-12-02T11:36:38Z',
            'items': [
              {'name': 'Peanut Butter Pop', 'quantity': 2, 'unitPrice': 3.49},
            ],
            'auditTrail': [
              {
                'occurredAt': '2026-12-02T11:36:38Z',
                'eventType': 'PaymentCompletedEvent',
                'stateAfter': 3,
                'details': 'Payment succeeded; saga completed.',
              },
            ],
          },
          {
            'orderId': 'attention-order',
            'totalAmount': 12.5,
            'state': 6,
            'failureReason': 'Inventory unavailable.',
            'createdAt': '2026-12-02T11:40:00Z',
            'items': [],
            'auditTrail': [],
          },
        ]),
        200,
        headers: {'content-type': 'application/json'},
      );
    });
    addTearDown(client.close);

    await tester.pumpWidget(MaterialApp(home: OrdersScreen(client: client)));
    await tester.pumpAndSettle();

    expect(find.text('completed-order'), findsOneWidget);
    expect(find.text('attention-order'), findsOneWidget);
    expect(find.text('Completed'), findsOneWidget);
    expect(find.text('NeedsAttention'), findsOneWidget);
    expect(find.text('2x Peanut Butter Pop'), findsOneWidget);

    await tester.tap(find.byType(ExpansionTile).first);
    await tester.pumpAndSettle();
    expect(find.text('Saga audit trail'), findsOneWidget);
    expect(find.text('PaymentCompletedEvent'), findsOneWidget);

    await tester.tap(find.byType(ExpansionTile).last);
    await tester.pumpAndSettle();
    expect(find.text('Failure reason: Inventory unavailable.'), findsOneWidget);
  });
}
