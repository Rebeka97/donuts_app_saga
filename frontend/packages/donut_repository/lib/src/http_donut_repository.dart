import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

import '../donut_repository.dart';

class HttpDonutRepository implements DonutRepo {
  HttpDonutRepository({
    required String baseUrl,
    String donutsPath = '/donuts',
    http.Client? httpClient,
    this._pollInterval = const Duration(seconds: 5),
  }) : _baseUrl = baseUrl.endsWith('/')
           ? baseUrl.substring(0, baseUrl.length - 1)
           : baseUrl,
       _donutsPath = donutsPath.startsWith('/') ? donutsPath : '/$donutsPath',
       _httpClient = httpClient ?? http.Client();

  final String _baseUrl;
  final String _donutsPath;
  final http.Client _httpClient;
  final Duration _pollInterval;

  Future<List<Donut>> fetchDonuts() async {
    final response = await _httpClient.get(
      Uri.parse('$_baseUrl$_donutsPath'),
      headers: const {'Accept': 'application/json'},
    );

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw StateError(
        'Donut catalog request failed (HTTP ${response.statusCode}).',
      );
    }

    final decoded = jsonDecode(response.body);
    final List<dynamic> rawList;

    if (decoded is List<dynamic>) {
      rawList = decoded;
    } else if (decoded is Map<String, dynamic>) {
      final candidate =
          decoded['items'] ?? decoded['donuts'] ?? decoded['data'];
      if (candidate is! List<dynamic>) {
        throw const FormatException(
          'Expected a list of donuts in JSON response.',
        );
      }
      rawList = candidate;
    } else {
      throw const FormatException('Unexpected JSON format for donuts catalog.');
    }

    return rawList.asMap().entries.map((entry) {
      final index = entry.key;
      final item = entry.value;
      if (item is! Map<String, dynamic>) {
        throw const FormatException('Each donut entry must be a JSON object.');
      }

      final normalized = Map<String, dynamic>.from(item);
      final id = (normalized['donutId'] ?? normalized['id'] ?? 'donut-$index')
          .toString();
      normalized['donutId'] = id;
      normalized['picture'] ??= '';
      normalized['isFilled'] ??= false;
      normalized['isGlazed'] ??= false;
      normalized['name'] ??= 'Donut';
      normalized['description'] ??= normalized['decription'] ?? '';
      normalized['price'] ??= 0.0;
      normalized['discount'] ??= 0.0;
      normalized['availableQuantity'] ??= 100;
      normalized['macros'] ??= <String, dynamic>{
        'calories': null,
        'protein': null,
        'fat': null,
        'carbs': null,
      };

      final entity = DonutEntity.fromDocument(normalized, id);
      return Donut.fromEntity(entity);
    }).toList();
  }

  @override
  Stream<List<Donut>> getDonuts() async* {
    yield await fetchDonuts();

    if (_pollInterval > Duration.zero) {
      await for (final _ in Stream<void>.periodic(_pollInterval)) {
        yield await fetchDonuts();
      }
    }
  }

  void dispose() {
    _httpClient.close();
  }
}
