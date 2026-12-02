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

  @override
  List<Object?> get props => [items];
}

class CartCubit extends Cubit<CartState> {
  CartCubit() : super(const CartState());

  void addDonut(Donut donut, {int quantity = 1}) {
    if (quantity <= 0) return;

    final updated = List<CartItem>.from(state.items);
    final index = updated.indexWhere(
      (item) => item.donut.donutId == donut.donutId,
    );

    if (index >= 0) {
      final current = updated[index];
      updated[index] = current.copyWith(quantity: current.quantity + quantity);
    } else {
      updated.add(CartItem(donut: donut, quantity: quantity));
    }

    emit(CartState(items: updated));
  }

  void updateQuantity(String donutId, int quantity) {
    if (quantity <= 0) {
      removeDonut(donutId);
      return;
    }

    final updated = state.items
        .map(
          (item) => item.donut.donutId == donutId
              ? item.copyWith(quantity: quantity)
              : item,
        )
        .toList();

    emit(CartState(items: updated));
  }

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