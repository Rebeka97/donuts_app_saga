import 'package:donut_repository/donut_repository.dart';
import 'package:equatable/equatable.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

class CartItem extends Equatable {
  final Donut donut;
  final int quantity;

  const CartItem({required this.donut, required this.quantity});

  double get effectiveUnitPrice =>
      donut.discount != 0 ? (donut.price - donut.discount) : donut.price;

  double get subtotal => effectiveUnitPrice * quantity;

  CartItem copyWith({Donut? donut, int? quantity}) {
    return CartItem(
      donut: donut ?? this.donut,
      quantity: quantity ?? this.quantity,
    );
  }

  @override
  List<Object?> get props => [donut, quantity];
}

class CartState extends Equatable {
  final List<CartItem> items;

  const CartState({this.items = const []});

  int get totalCount => items.fold(0, (sum, item) => sum + item.quantity);

  double get totalPrice => items.fold(0.0, (sum, item) => sum + item.subtotal);

  bool get hasStockIssues =>
      items.any((item) => item.quantity > item.donut.availableQuantity);

  @override
  List<Object?> get props => [items];
}

class CartCubit extends Cubit<CartState> {
  CartCubit() : super(const CartState());

  final Map<String, int> _availableQuantities = {};

  bool addDonut(Donut donut, {int quantity = 1}) {
    final updated = List<CartItem>.from(state.items);
    final index = updated.indexWhere(
      (item) => item.donut.donutId == donut.donutId,
    );
    final current = index >= 0 ? updated[index] : null;
    final cachedAvailability = _availableQuantities[donut.donutId];
    final availableQuantity =
        cachedAvailability ??
        (current == null
            ? donut.availableQuantity
            : current.donut.availableQuantity < donut.availableQuantity
            ? current.donut.availableQuantity
            : donut.availableQuantity);
    final effectiveDonut = _withAvailability(donut, availableQuantity);
    if (quantity <= 0 || quantity > availableQuantity) return false;

    if (current != null) {
      final updatedQuantity = current.quantity + quantity;
      if (updatedQuantity > availableQuantity) return false;
      updated[index] = current.copyWith(
        donut: effectiveDonut,
        quantity: updatedQuantity,
      );
    } else {
      updated.add(CartItem(donut: effectiveDonut, quantity: quantity));
    }

    emit(CartState(items: updated));
    return true;
  }

  bool updateQuantity(String donutId, int quantity) {
    if (quantity <= 0) {
      removeDonut(donutId);
      return true;
    }

    final matchingItems = state.items.where(
      (item) => item.donut.donutId == donutId,
    );
    if (matchingItems.isEmpty) return false;
    final item = matchingItems.first;
    if (quantity > item.donut.availableQuantity) return false;

    final updated = state.items
        .map(
          (item) => item.donut.donutId == donutId
              ? item.copyWith(quantity: quantity)
              : item,
        )
        .toList();

    emit(CartState(items: updated));
    return true;
  }

  void updateAvailability(List<Donut> donuts) {
    final latestById = {for (final donut in donuts) donut.donutId: donut};
    for (final donut in donuts) {
      _availableQuantities[donut.donutId] = donut.availableQuantity;
    }

    var changed = false;
    final updated = state.items.map((item) {
      final latest = latestById[item.donut.donutId];
      if (latest == null ||
          latest.availableQuantity == item.donut.availableQuantity) {
        return item;
      }

      changed = true;
      return item.copyWith(donut: latest);
    }).toList();

    if (changed) emit(CartState(items: updated));
  }

  Donut _withAvailability(Donut donut, int availableQuantity) => Donut(
    donutId: donut.donutId,
    picture: donut.picture,
    isFilled: donut.isFilled,
    isGlazed: donut.isGlazed,
    name: donut.name,
    description: donut.description,
    price: donut.price,
    discount: donut.discount,
    availableQuantity: availableQuantity,
    macros: donut.macros,
  );

  void removeDonut(String donutId) {
    final updated = state.items
        .where((item) => item.donut.donutId != donutId)
        .toList();
    emit(CartState(items: updated));
  }

  void clear() {
    emit(const CartState());
  }
}
