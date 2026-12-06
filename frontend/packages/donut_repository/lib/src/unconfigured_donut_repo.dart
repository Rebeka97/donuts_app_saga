import 'donut_repo.dart';
import 'models/donut.dart';

class UnconfiguredDonutRepo implements DonutRepo {
  @override
  Stream<List<Donut>> getDonuts() => Stream.error(
    StateError('Donut catalog is unavailable: the backend is not configured.'),
  );
}
